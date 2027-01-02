"""Read-only, exact-build evidence for NODE serialization and pivot translation.
No game code executes; this is not a live writer or callable ABI."""
import argparse
import pathlib
import struct
import sys
sys.dont_write_bytecode = True
import capstone
import pefile
from verify_dependency_contract import EXE_SHA, need, read_exact


def verify(exe):
    pe = pefile.PE(data=exe, fast_load=True)
    base = pe.OPTIONAL_HEADER.ImageBase
    need(base == 0x140000000, "Unqualified image base")
    md = capstone.Cs(capstone.CS_ARCH_X86, capstone.CS_MODE_64)
    md.detail = True
    ins = {}
    for start, end in [(0x14022dc10, 0x14022dd59), (0x14022dda0, 0x14022dec1),
                       (0x1405f4b30, 0x1405f4cbc), (0x1405f4cc0, 0x1405f4dba),
                       (0x14022afe0, 0x14022b180), (0x14022b320, 0x14022b415),
                       (0x14013a4a0, 0x14013a4d4), (0x1401ef785, 0x1401ef825),
                       (0x14022c020, 0x14022c090)]:
        ins.update((i.address, i) for i in
                   md.disasm(pe.get_data(start-base,end-start),start))
    anchors = {
        # Load serialized flags, pivot xyz, two matrices, parent and attachment.
        0x14022dc27: ("lea", "rsi, [rdx + 0x120]"),
        0x14022dc31: ("call", "0x1405a83e0"),
        0x14022dc44: ("call", "0x1405a8040"),
        0x14022dc68: ("call", "0x1405a8040"),
        0x14022dc8c: ("call", "0x1405a8040"),
        0x14022dca2: ("lea", "rcx, [rdi + 0x40]"),
        0x14022dca9: ("call", "0x1405f4b30"),
        0x14022dcae: ("lea", "rcx, [rdi + 0x80]"),
        0x14022dcb8: ("call", "0x1405f4b30"),
        0x14022dcc3: ("movss", "dword ptr [rdi + 0x100], xmm0"),
        0x14022dcd1: ("movss", "dword ptr [rdi + 0x104], xmm1"),
        0x14022dcdf: ("movss", "dword ptr [rdi + 0x108], xmm0"),
        0x14022dcf7: ("lea", "rcx, [rdi + 0x168]"),
        0x14022dd06: ("lea", "rdx, [rdi + 0x114]"),
        0x14022dd10: ("call", "0x1405a83e0"),
        0x14022dd36: ("and", "dword ptr [rsi], 0xfffffffd"),
        # Write-side confirms same ordering.
        0x14022ddb5: ("mov", "edx, dword ptr [rdx + 0x120]"),
        0x14022ddc7: ("movss", "xmm1, dword ptr [rdi + 0x100]"),
        0x14022ddd8: ("movss", "xmm1, dword ptr [rdi + 0x104]"),
        0x14022dde9: ("movss", "xmm1, dword ptr [rdi + 0x108]"),
        0x14022ddf4: ("lea", "rcx, [rdi + 0x40]"),
        0x14022ddfb: ("call", "0x1405f4cc0"),
        0x14022de00: ("lea", "rcx, [rdi + 0x80]"),
        0x14022de0a: ("call", "0x1405f4cc0"),
        # Recompute from the local matrix and pivot bit, compose parent,
        # write world cache and set its validity bit.
        0x14022b332: ("test", "byte ptr [rcx + 0x120], 1"),
        0x14022b339: ("lea", "r8, [rcx + 0x40]"),
        0x14022b363: ("je", "0x14022b39c"),
        0x14022b365: ("movaps", "xmm0, xmmword ptr [rcx + 0x100]"),
        0x14022b378: ("call", "0x14022afe0"),
        0x14022b39c: ("mov", "rcx, qword ptr [rbx + 0x118]"),
        0x14022b3a8: ("mov", "edx, dword ptr [rbx + 0x114]"),
        0x14022b3ae: ("test", "edx, edx"),
        0x14022b3b2: ("call", "0x14013a4a0"),
        0x14022b3bc: ("call", "qword ptr [rax + 0x220]"),
        0x14022b3cd: ("call", "0x14022b420"),
        0x14022b3e1: ("movaps", "xmmword ptr [rbx + 0x80], xmm0"),
        0x14022b3fd: ("or", "dword ptr [rbx + 0x120], 2"),
        0x14013a4af: ("shr", "eax, 1"),
        0x14013a4b5: ("call", "0x14022b320"),
        # Raw local setter stores xyz, clears cache-valid bit recursively.
        0x1401ef7b7: ("movaps", "xmm0, xmmword ptr [rdi + 0x70]"),
        0x1401ef801: ("blendps", "xmm6, xmmword ptr [rdi + 0x70], 8"),
        0x1401ef808: ("movaps", "xmmword ptr [rdi + 0x70], xmm6"),
        0x1401ef80c: ("xor", "r8d, r8d"),
        0x1401ef80f: ("lea", "edx, [r8 + 2]"),
        0x1401ef816: ("call", "0x14022c020"),
        0x14022c033: ("and", "eax, dword ptr [rcx + 0x120]"),
        0x14022c03c: ("mov", "dword ptr [rcx + 0x120], eax"),
        0x14022c073: ("call", "0x14022c020"),
        # Pivot SIMD: transpose basis components, square/sum per row;
        # reciprocal refinement computes inverse basis-row length.
        0x14022b047: ("unpcklps", "xmm4, xmm0"),
        0x14022b04e: ("unpckhps", "xmm2, xmmword ptr [r8 + 0x20]"),
        0x14022b065: ("unpckhps", "xmm4, xmm0"),
        0x14022b068: ("unpcklps", "xmm3, xmm0"),
        0x14022b072: ("unpcklps", "xmm2, xmm0"),
        0x14022b07c: ("mulps", "xmm2, xmm2"),
        0x14022b07f: ("mulps", "xmm4, xmm4"),
        0x14022b082: ("mulps", "xmm3, xmm3"),
        0x14022b085: ("addps", "xmm4, xmm2"),
        0x14022b08c: ("addps", "xmm4, xmm3"),
        0x14022b08f: ("rsqrtps", "xmm3, xmm4"),
        0x14022b0c2: ("rcpps", "xmm3, xmm1"),
        0x14022b104: ("rcpps", "xmm3, xmm4"),
        0x14022b0ee: ("mulps", "xmm2, xmm9"),
        0x14022b100: ("mulps", "xmm0, xmm10"),
        0x14022b107: ("addps", "xmm2, xmm0"),
        0x14022b153: ("mulps", "xmm5, xmmword ptr [r8 + 0x20]"),
        0x14022b158: ("addps", "xmm2, xmm5"),
        0x14022b15b: ("mulps", "xmm2, xmm0"),
        0x14022b15e: ("addps", "xmm2, xmmword ptr [r8 + 0x30]"),
        0x14022b163: ("addps", "xmm2, xmmword ptr [rdx]"),
        0x14022b170: ("blendps", "xmm4, xmmword ptr [rcx + 0x30], 8"),
        0x14022b177: ("movaps", "xmmword ptr [rcx + 0x30], xmm4"),
    }
    for address,(mnemonic,operand) in anchors.items():
        i=ins.get(address)
        need(i is not None and (i.mnemonic,i.op_str)==(mnemonic,operand),
             f"Native NODE evidence changed at {address:x}")
    # Exact matrix methods read/write all 16 serialized float words in reverse order.
    read_operands=[i.operands[1].mem.disp if i.mnemonic=="lea" else 0
        for a,i in ins.items() if 0x1405f4b9a<=a<=0x1405f4c74 and
        ((i.mnemonic=="lea" and i.op_str.startswith("rdx, [rbx")) or
         (i.mnemonic=="mov" and i.op_str=="rdx, rbx"))]
    write_operands=[i.operands[1].mem.disp
        for a,i in ins.items() if 0x1405f4cca<=a<=0x1405f4da8 and
        i.mnemonic=="movss" and "dword ptr [" in i.op_str]
    need(read_operands==write_operands==list(range(60,-1,-4)), "Matrix word order changed")
    constants={0x14022aff0:(0x80000000,)*4,0x14022b01f:(0x3f800000,)*4,
               0x14022b075:(0x3f000000,)*4,0x14022b09e:(0,0,0,0xffffffff),
               0x14022b0f2:(0,0,0,0x3f800000),0x14022b111:(0,0,0,0xffffffff),
               0x14022b169:(0,0,0,0x3f800000)}
    for address,expected in constants.items():
        i=ins[address]
        dest=i.address+i.size+i.operands[1].mem.disp
        need(struct.unpack("<4I",pe.get_data(dest-base,16))==expected,"SIMD constant changed")
    print(f"PASS {len(anchors)} exact native NODE anchors, both reverse matrix word orders, seven SIMD constants.")
    print("Pivot adjustment depends on pivot/basis, not raw local translation; loader clears world-valid bit.")
    print("Native live registration, attachment transforms and rendering remain unverified.")


if __name__=="__main__":
    arg=argparse.ArgumentParser(description=__doc__)
    arg.add_argument("game_root",type=pathlib.Path)
    root=arg.parse_args().game_root
    verify(read_exact(root,"DetroitBecomeHuman.exe",EXE_SHA,57986328))
