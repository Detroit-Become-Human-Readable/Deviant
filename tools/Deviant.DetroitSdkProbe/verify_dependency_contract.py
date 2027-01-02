"""Read-only exact-build DEP parser/consumer evidence and PC-v18 corpus census.
Requires local pefile and capstone; never executes game code or modifies files.
"""
import argparse
import bisect
import collections
import hashlib
import pathlib
import struct

import capstone
import pefile

EXE_SHA = "ecf52321921387e683904e089082d76b973326fc093af14e524056715519c1cf"
IDX_SHA = "e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4"
DEP_SHA = "c47f0fde7bd550ac88fca73ce67c97500460b788af5add98d18e756892ffee9e"
MAGIC = b"QUANTICDREAMTABINDEX"


def need(condition, reason):
    if not condition:
        raise ValueError(reason)


def read_exact(root, name, digest, length):
    path = root / name
    need(path.is_file() and path.stat().st_size == length, f"{name}: wrong source extent")
    data = path.read_bytes()
    need(hashlib.sha256(data).hexdigest() == digest, f"{name}: unrecognized source")
    return data


def verify_instructions(exe):
    pe = pefile.PE(data=exe, fast_load=True)
    base = pe.OPTIONAL_HEADER.ImageBase
    need(base == 0x140000000, "Wrong image base")
    md = capstone.Cs(capstone.CS_ARCH_X86, capstone.CS_MODE_64)
    # Independently disassemble exact executable bytes at qualified function boundaries.
    spans = [
        (0x140528d90, 0x140528ecc),
        (0x14052aa30, 0x14052ad52),
        (0x14052ade0, 0x14052af2d),
        (0x14052b120, 0x14052b1ec),
        (0x14053cd30, 0x14053ce2c),
        (0x140588a70, 0x140588c7e),
    ]
    instructions = {}
    for start, end in spans:
        decoded = list(md.disasm(pe.get_data(start - base, end - start), start))
        need(decoded and decoded[-1].address + decoded[-1].size == end,
             f"Unexpected instruction boundary at {start:x}")
        instructions.update((ins.address, (ins.mnemonic, ins.op_str)) for ins in decoded)

    anchors = {
        # Version-18 archive startup invokes the DEP reader after the index reader.
        0x140528e4b: ("call", "0x140528d10"),
        0x140528e6d: ("call", "0x14052aa30"),
        # Each outer type group has a count; each ID supplies its own reference list.
        0x14052ab1b: ("call", "qword ptr [rax + 0xe8]"),
        0x14052ab2b: ("call", "qword ptr [r8 + 0xe8]"),
        0x14052ab7f: ("call", "qword ptr [rax + 0xe8]"),
        0x14052ac70: ("call", "0x14052b030"),
        0x14052ad13: ("cmp", "r13d, dword ptr [rbp - 0x49]"),
        # Five separate 32-bit reads, followed by complete 20-byte record storage.
        0x14052ae6b: ("call", "qword ptr [rax + 0xe8]"),
        0x14052ae7c: ("call", "qword ptr [rax + 0xe8]"),
        0x14052ae8d: ("call", "qword ptr [rax + 0xe8]"),
        0x14052ae9e: ("call", "qword ptr [rax + 0xe8]"),
        0x14052aeaf: ("call", "qword ptr [rax + 0xe8]"),
        0x14052aefa: ("movups", "xmm0, xmmword ptr [rsp + 0x28]"),
        0x14052aeff: ("movups", "xmmword ptr [r8], xmm0"),
        0x14052af03: ("mov", "eax, dword ptr [rsp + 0x38]"),
        0x14052af07: ("mov", "dword ptr [r8 + 0x10], eax"),
        # Dependency list copied in 20-byte records.
        0x14052b1ae: ("lea", "r8, [rbp*4]"),
        0x14052b1be: ("add", "r8, rbp"),
        0x14052b1c1: ("shl", "r8, 2"),
        0x14052b1c9: ("call", "0x140d60376"),
        0x14053cd98: ("call", "0x14052b120"),
        0x14053ce14: ("call", "0x14052b120"),
        # One actual caller consumes only the typed pair, not words 2/3/4.
        0x140588b27: ("call", "0x14053cd30"),
        0x140588b80: ("mov", "r14d, dword ptr [rbx]"),
        0x140588b83: ("mov", "r15d, dword ptr [rbx + 4]"),
        0x140588b90: ("call", "0x140588120"),
        0x140588bb4: ("call", "0x14053fc80"),
        0x140588bb9: ("add", "rbx, 0x14"),
    }
    for address, expected in anchors.items():
        need(instructions.get(address) == expected,
             f"Static instruction evidence differs at {address:x}")
    # Check the entire loop's only direct accesses to the dependency record.
    loop = [(addr, ins) for addr, ins in instructions.items() if 0x140588b80 <= addr < 0x140588bc3]
    record_accesses = [ins for _, ins in loop if "[rbx" in ins[1]]
    need(record_accesses == [
        ("mov", "r14d, dword ptr [rbx]"),
        ("mov", "r15d, dword ptr [rbx + 4]"),
    ], "Dependency consumer reads another record field")
    print(f"PASS {len(anchors)} static instructions: grouped DEP reader, exact 20-byte storage/copy; one typed-pair-only consumer")
    print("No claim about other consumers, runtime allocation, or callable loader ABI.")


def verify_archive_lifecycle(exe):
    """Verify observed wrapper behavior only, not a supported call ABI."""
    pe = pefile.PE(data=exe, fast_load=True)
    base = pe.OPTIONAL_HEADER.ImageBase
    md = capstone.Cs(capstone.CS_ARCH_X86, capstone.CS_MODE_64)
    md.detail = True
    spans = [
        (0x1407c9500, 0x1407c965a), (0x1407c9670, 0x1407c97c6),
        (0x140696f90, 0x14069725e), (0x140697260, 0x140697531),
        (0x14053d1f0, 0x14053d2d4), (0x14053d440, 0x14053d647),
        (0x14053d650, 0x14053d8d4), (0x140528d90, 0x140528ecc),
        (0x14053cd30, 0x14053ce27),
    ]
    decoded = {}
    for start, end in spans:
        decoded.update((i.address, i) for i in
                       md.disasm(pe.get_data(start - base, end - start), start))
    anchors = {
        # Both script wrappers discard any operation result.
        0x1407c963b: ("call", "0x140696f90"),
        0x1407c964c: ("xor", "eax, eax"),
        0x1407c97ab: ("call", "0x140697260"),
        0x1407c97bc: ("xor", "eax, eax"),
        # Add first invokes the stem-based removal path, then registers
        # before loading. It never checks the returned load status here.
        0x140696fcb: ("call", "0x140697260"),
        0x1406971a7: ("mov", "edx, 0x230"),
        0x1406971e6: ("call", "0x140528250"),
        0x140697208: ("mov", "r9d, 3"),
        0x14069721c: ("call", "0x14053d1f0"),
        0x140697221: ("mov", "rbx, rax"),
        0x140697227: ("call", "0x140528d90"),
        0x14069722c: ("mov", "byte ptr [rbx + 0x90], 1"),
        0x140697236: ("call", "0x140598e30"),
        0x140528e9e: ("lea", "rdx, [rsp + 0x30]"),
        0x140528eab: ("xor", "bl, bl"),
        0x140528eb8: ("movzx", "eax, bl"),
        # Registry record stores role, archive pointer and supplied name.
        0x14053d233: ("mov", "edx, 0xa8"),
        0x14053d2a7: ("call", "0x1405c8f10"),
        0x14053d2ac: ("mov", "dword ptr [rbx + 0x58], edi"),
        0x14053d2af: ("mov", "qword ptr [rbx + 0x60], rsi"),
        0x14053d2b9: ("call", "0x14053d440"),
        0x14053d49f: ("cmp", "r9d, 3"),
        0x14053d4a9: ("lea", "rbx, [rdi + 0x178]"),
        0x14053d4ca: ("shr", "rcx, 1"),
        0x14053d4cd: ("lea", "r8, [rax + rcx*8]"),
        0x14053d4de: ("mov", "dword ptr [rbx + 8], eax"),
        0x14053d4ef: ("mov", "qword ptr [r8], rax"),
        # Dependency fallback searches this list backwards, not a
        # general proof that resource overrides have that precedence.
        0x14053cdaa: ("mov", "eax, dword ptr [rbp + 0x180]"),
        0x14053cdb2: ("sub", "eax, 1"),
        0x14053cdc0: ("mov", "rax, qword ptr [rbp + 0x178]"),
        0x14053cdcb: ("cmp", "r9, r14"),
        0x14053ce1f: ("sub", "rdi, 1"),
        # Removal searches by first matching name length and bytes.
        # There is no role check in the name-match loop.
        0x140697458: ("mov", "edi, dword ptr [r13 + 0x180]"),
        0x14069745f: ("shr", "edi, 1"),
        0x140697467: ("mov", "rsi, qword ptr [r13 + 0x178]"),
        0x140697486: ("movsxd", "r8, dword ptr [rax + 0x50]"),
        0x14069748a: ("cmp", "r8d, r14d"),
        0x1406974a7: ("call", "0x140d6038e"),
        0x1406974ae: ("je", "0x1406974b8"),
        0x1406974cc: ("call", "0x14053d650"),
        0x1406974d5: ("call", "0x140528ed0"),
        0x1406974dd: ("call", "0x140599050"),
        0x1406974eb: ("call", "0x14053d650"),
        0x140697500: ("call", "0x140d5ecdc"),
        # The resource-cleanup pass obtains a class then a typed ID
        # and calls a release operation; ownership is not proved.
        0x14053d7ba: ("mov", "esi, dword ptr [rcx]"),
        0x14053d7bf: ("call", "0x1405665b0"),
        0x14053d7df: ("call", "0x140589480"),
        0x14053d7ec: ("call", "0x140578750"),
        0x14053d853: ("cmp", "qword ptr [rdx + rax*8], rbp"),
        0x14053d8b7: ("call", "0x1401731c0"),
    }
    for address, expected in anchors.items():
        i = decoded.get(address)
        need(i is not None and (i.mnemonic, i.op_str) == expected,
             f"Archive lifecycle evidence differs at {address:x}")
    suffixes = (b".idx", b".dbg", b".dep", b".dat")
    for address, suffix in zip(
            (0x14069700e, 0x14069707a, 0x1406970e6, 0x140697152), suffixes):
        i = decoded[address]
        need(i.mnemonic == "lea" and i.operands[1].mem.base == capstone.x86.X86_REG_RIP,
             "Unexpected archive suffix reference")
        target = i.address + i.size + i.operands[1].mem.disp
        need(pe.get_data(target - base, len(suffix) + 1) == suffix + b"\0",
             "Unexpected archive suffix")
    # All instructions between the archive load and subsequent
    # enumeration must be precisely this straight-line sequence.
    after = [(i.mnemonic, i.op_str) for a, i in decoded.items()
             if 0x140697227 <= a <= 0x140697236]
    need(after == [
        ("call", "0x140528d90"),
        ("mov", "byte ptr [rbx + 0x90], 1"),
        ("mov", "rcx, rbx"),
        ("call", "0x140598e30"),
    ], "Archive load status handling changed")
    print(f"PASS {len(anchors)} lifecycle anchors and four filename suffixes")
    print("Add registers before load, returns no success status, and removes by matching name; "
          "unload ownership/override behavior is not qualified.")

def verify_resource_lookup(exe):
    """Prove selected static lookup behavior; not a callable API."""
    pe = pefile.PE(data=exe, fast_load=True)
    base = pe.OPTIONAL_HEADER.ImageBase
    md = capstone.Cs(capstone.CS_ARCH_X86, capstone.CS_MODE_64)
    ins = {}
    for start, end in [(0x14053ce50, 0x14053ce93), (0x14053cea0, 0x14053d16b),
                      (0x140529e60, 0x14052a034), (0x140589480, 0x1405895f4),
                      (0x140589670, 0x14058970f), (0x14058828f, 0x14058830f)]:
        ins.update((i.address,(i.mnemonic,i.op_str)) for i in
                   md.disasm(pe.get_data(start-base,end-start),start))
    anchors = {
        # Resource request checks the registered class object before archive fallback.
        0x140588293: ("call", "0x14053ce50"),
        0x140588298: ("test", "rax, rax"),
        0x14058829b: ("jne", "0x140588273"),
        0x1405882b2: ("mov", "qword ptr [rsp + 0x20], 0"),
        0x1405882bf: ("call", "0x14053cea0"),
        0x1405882c9: ("test", "rdi, rdi"),
        0x14053ce5c: ("call", "0x1405665b0"),
        0x14053ce7c: ("call", "0x140589480"),
        # The fallback checks each archive from last to first.
        # A non-null supplied record restricts that search to that record.
        0x14053cef6: ("test", "r8d, r8d"),
        0x14053cef9: ("jle", "0x14053d15f"),
        0x14053ceff: ("mov", "eax, dword ptr [rcx + 0x180]"),
        0x14053cf07: ("sub", "eax, 1"),
        0x14053cf1d: ("mov", "rbp, qword ptr [rsp + 0x80]"),
        0x14053cf30: ("mov", "rax, qword ptr [r15 + 0x178]"),
        0x14053cf37: ("mov", "r14, qword ptr [rax + rsi*8]"),
        0x14053cf3b: ("cmp", "r14, rbp"),
        0x14053cf40: ("test", "rbp, rbp"),
        0x14053cf43: ("jne", "0x14053cf60"),
        0x14053cf57: ("call", "0x140529e60"),
        0x14053cf5e: ("jne", "0x14053cf6b"),
        0x14053cf60: ("sub", "rsi, 1"),
        0x14053cf64: ("jns", "0x14053cf30"),
        0x14053d147: ("mov", "qword ptr [rbx + 0x10], r14"),
        # Native per-archive lookup rejects non-positive signed IDs and
        # compares full type/ID inside low-byte buckets.
        0x140529e71: ("test", "r9d, r9d"),
        0x140529e74: ("jg", "0x140529e7f"),
        0x140529eb8: ("and", "ebx, 0x800000ff"),
        0x140529ef5: ("cmp", "dword ptr [r11], r13d"),
        0x140529f48: ("mov", "edx, dword ptr [rdi + rcx*4 + 0x400]"),
        0x140529f4f: ("cmp", "edx, r10d"),
        0x140529fcf: ("cmp", "dword ptr [rcx], r13d"),
        0x140529fde: ("call", "0x14052c300"),
        # Class-global table hash ignores high bit only for bucket
        # selection; equality compares full ID and follows the chain.
        0x1405894d9: ("lea", "rsi, [rcx + 0x1f8]"),
        0x140589503: ("mov", "rdx, qword ptr [rdi + 0x200]"),
        0x140589593: ("btr", "eax, 0x1f"),
        0x14058959d: ("div", "dword ptr [rcx]"),
        0x1405895b0: ("cmp", "dword ptr [rbx + 8], r14d"),
        0x1405895b6: ("mov", "rbx, qword ptr [rbx + 0x18]"),
        # One insertion helper prepends the record without a duplicate
        # check in that helper. Other callers may enforce uniqueness.
        0x1405896b1: ("mov", "eax, dword ptr [rsi + 8]"),
        0x1405896bd: ("btr", "eax, 0x1f"),
        0x1405896c1: ("div", "dword ptr [rbx + 0x208]"),
        0x1405896c9: ("mov", "rax, qword ptr [r8 + rdx*8]"),
        0x1405896cd: ("mov", "qword ptr [r8 + rdx*8], rsi"),
        0x1405896e0: ("mov", "qword ptr [rsi + 0x18], rax"),
        0x1405896e4: ("mov", "qword ptr [rax + 0x10], rsi"),
    }
    for address, expected in anchors.items():
        need(ins.get(address)==expected,f"Native typed lookup evidence changed at {address:x}")
    print(f"PASS {len(anchors)} native typed lookup anchors: loaded object before archive fallback; exact positive signed ID; reverse archive selection.")
    print("No claim that duplicate IDs are safe or that all callers share one override policy.")

def verify_direct_dependency_callers(exe):
    """Bounded exact executable references to the known DEP parse/copy chain.
    Absence of these reference encodings does not prove absence of indirect calls."""
    pe = pefile.PE(data=exe, fast_load=True)
    base = pe.OPTIONAL_HEADER.ImageBase
    pe.parse_data_directories(directories=[pefile.DIRECTORY_ENTRY["IMAGE_DIRECTORY_ENTRY_EXCEPTION"]])
    ranges = sorted((base+x.struct.BeginAddress,base+x.struct.EndAddress)
                    for x in pe.DIRECTORY_ENTRY_EXCEPTION)
    starts=[lo for lo,_ in ranges]
    targets={0x14052aa30,0x14052ade0,0x14052b030,0x14052b120,0x14053cd30}
    expected={(0x140528e6d,0x14052aa30),(0x14052ac70,0x14052b030),
              (0x14052b08a,0x14052ade0),(0x14053cd98,0x14052b120),
              (0x14053ce14,0x14052b120),(0x140588b27,0x14053cd30)}
    found=set()
    md=capstone.Cs(capstone.CS_ARCH_X86,capstone.CS_MODE_64)
    for section in pe.sections:
        data=section.get_data(); at_base=base+section.VirtualAddress
        for target in targets:
            # Direct full absolute pointer encoding does not occur in disk sections.
            need(struct.pack("<Q",target) not in data, f"Absolute DEP routine pointer {target:x}")
        if not section.Characteristics & 0x20000000:
            continue
        for opcode in (bytes((0xe8,)),bytes((0xe9,)),bytes((0x8d,)),bytes((0x8b,))):
            pos=0
            while True:
                pos=data.find(opcode,pos)
                if pos<0:
                    break
                addr=at_base+pos
                target=None
                if opcode in (bytes((0xe8,)),bytes((0xe9,))) and pos+5<=len(data):
                    target=addr+5+struct.unpack_from("<i",data,pos+1)[0]
                elif pos+6<=len(data) and data[pos+1]&0xc7==5:
                    target=addr+6+struct.unpack_from("<i",data,pos+2)[0]
                if target in targets:
                    # All matching E8 encodings must be decoded calls, within
                    # an exact unwind span. Unexpected reference bytes fail closed.
                    need(opcode==bytes((0xe8,)), f"Other DEP reference encoding at {addr:x}")
                    index=bisect.bisect_right(starts,addr)-1
                    lo,hi=ranges[index]
                    need(lo<=addr<hi and any(i.address==addr and i.mnemonic=="call" and
                        i.op_str==hex(target) for i in md.disasm(pe.get_data(lo-base,hi-lo),lo)),
                        f"Unqualified DEP call reference at {addr:x}")
                    found.add((addr,target))
                pos+=1
    need(found==expected,"Direct DEP routine caller set changed")
    print("PASS six decoded direct CALLs to five DEP chain routines across executable sections; no matching E9, common RIP LEA/MOV or full absolute pointer encodings.")
    print("This supports the observed typed-pair-only consumer but does not prove absence of indirect/computed references.")

def inspect_table(idx, dep):
    need(idx[:20] == dep[:20] == MAGIC, "Unexpected header magic")
    need(struct.unpack_from(">I", idx, 20)[0] == struct.unpack_from(">I", dep, 20)[0] == 18,
         "Unsupported version")
    declared = struct.unpack_from(">I", idx, 101)[0]
    need(declared == struct.unpack_from(">I", dep, 24)[0] == 373748
         and len(idx) == 105 + 28 * declared, "Owner count/extent mismatch")
    # Unique matching outer rows are a separate observation, not a nested-ID lookup.
    top = {}
    max_typed_id = 0
    for ordinal, row in enumerate(struct.iter_unpack(">7I", memoryview(idx)[105:])):
        key = row[0], row[2]
        need(0 < row[2] < 2**31, "Non-positive native archive ID")
        max_typed_id = max(max_typed_id, row[2])
        top[key] = (ordinal, row[3], row[4], row[5], row[6]) if key not in top else None
    by_word2 = {}
    word2_frequency = collections.Counter()
    by_key = {}
    stats = collections.Counter()
    groups = collections.Counter()
    at = 28
    for ordinal, row in enumerate(struct.iter_unpack(">7I", memoryview(idx)[105:])):
        need(at + 16 <= len(dep), "Truncated group")
        typ, group_count, ident, count = struct.unpack_from(">4I", dep, at)
        at += 16
        need((typ, group_count, ident) == row[:3] and group_count == 1,
             f"Owner key/group shape mismatch {ordinal}")
        need(at + count * 20 <= len(dep), "Truncated references")
        groups[group_count] += 1
        keys = set()
        word2s = set()
        previous = -1
        ascending = True
        for ref in struct.iter_unpack(">5I", memoryview(dep)[at:at + 20 * count]):
            t, i, w2, w3, w4 = ref
            need(0 < i < 2**31, "Non-positive native dependency ID")
            max_typed_id = max(max_typed_id, i)
            key = (t, i)
            need(key not in keys and w2 not in word2s, "Duplicate within an owner")
            keys.add(key)
            word2s.add(w2)
            ascending &= w2 > previous
            previous = w2
            match = top.get(key)
            if match is not None:
                ordinal_match, stored_offset, stored_size, alternate_size, package = match
                stats["unique_top_refs"] += 1
                need(w2 not in (ordinal_match, ordinal_match + 1, stored_offset,
                                stored_offset // 2048, stored_size, alternate_size, package, i),
                     "Word2 unexpectedly matches a simple outer-row field")
            word2_frequency[w2] += 1
            prior = by_key.setdefault(key, (w2, w4))
            stats["typed_variant_refs"] += prior[0] != w2
            stats["word4_variant_refs"] += prior[1] != w4
            need(by_word2.setdefault(w2, (t, i, w4)) == (t, i, w4),
                 "Word2 is not associated with one typed key/word4 in this exact source")
            need(w3 == 0 and w4 != 0, "Opaque word distribution changed")
            stats["refs"] += 1
        at += count * 20
        if count:
            stats["nonempty"] += 1
            stats["ascending_word2"] += ascending
    need(at == len(dep), "Unexpected table suffix")
    need(max_typed_id == 528436, "Native typed ID range changed")
    print("All exact archive and DEP IDs are positive signed 32-bit; max 528436.")
    need(stats == {"refs": 1002543, "nonempty": 117586,
                   "ascending_word2": 82069, "typed_variant_refs": 112,
                   "word4_variant_refs": 112, "unique_top_refs": 547368}, "Corpus counts changed")
    need(len(by_key) == 741571 and len(by_word2) == 741652 and max(by_word2) == 34266994,
         "Corpus opaque identity distribution changed")
    print(f"PASS exact PC-v18 table: {declared} one-member owner groups; {stats['refs']} references; {stats['nonempty']} nonempty owners")
    print(f"Word2 keys {len(by_word2)}, typed keys {len(by_key)}, 112 variant references; 82069 ascending lists, not all.")
    distribution=collections.Counter()
    for word2,count in word2_frequency.items():
        word4=by_word2[word2][2]
        distribution["equal" if count==word4 else "fewer" if count<word4 else "more"]+=1
    need(distribution=={"equal":235616,"fewer":459581,"more":46455},"Opaque Word4 frequency pattern changed")
    print("Word4 is not simply the number of reference occurrences: 235616 equal, 459581 lower frequency, 46455 higher frequency.")
    print("Word2/word4 meanings and fresh allocation remain unqualified.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("game_root", type=pathlib.Path)
    root = parser.parse_args().game_root
    exe = read_exact(root, "DetroitBecomeHuman.exe", EXE_SHA, 57986328)
    idx = read_exact(root, "BigFile_PC.idx", IDX_SHA, 10465049)
    dep = read_exact(root, "BigFile_PC.dep", DEP_SHA, 26030856)
    verify_instructions(exe)
    verify_archive_lifecycle(exe)
    verify_resource_lookup(exe)
    verify_direct_dependency_callers(exe)
    inspect_table(idx, dep)


if __name__ == "__main__":
    main()
