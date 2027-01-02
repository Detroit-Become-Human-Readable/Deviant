-- Offline Lua 5.1 test. No engine/process calls.
local probe = assert(arg[1], 'probe path required')
local frame, event, unload
local ticks, readyCalls, viewportCalls, directorCalls = 0, 0, 0, 0
local log, state = {}, { scene='MENU', scene_active=true, generation=1, subscene=-1 }
local booting, now, ready = true, 0, true
local vi, di = {GetName='Game Display',GetType=4003,GetID=-1}, {GetName='CameraDirector_1',GetType=4204,GetID=1}
DBH = {
    IsBooting=function() return booting end,
    GetFrame=function() return ticks end,
    Perf={GetTimeMs=function() return now end},
    Log=function(s) log[#log+1]=s end,
    OnFrame=function(f) frame=f end,
    OnUnload=function(f) unload=f end,
    Game={OnEvent=function(f) event=f end, Flow={GetState=function() return state end}, Camera={
        IsReady=function() readyCalls=readyCalls+1; return ready end,
        GetViewportInfo=function() viewportCalls=viewportCalls+1; return vi end,
        GetDirectorInfo=function() directorCalls=directorCalls+1; return di end,
        GetCameraPosition=function() error('not qualified for menu') end,
        GetCamFOV=function() error('not qualified for menu') end
    }}
}
assert(loadfile(probe))()
assert(frame and event and unload and readyCalls==0 and #log==0, 'registration only on load')
local function step(ms) now=now+ms;ticks=ticks+1;frame() end
step(1000); assert(readyCalls==0,'no boot reads')
booting=false; state.scene='NOT MENU';step(1000);step(1000);assert(readyCalls==0,'exact menu only')
state.scene='MENU';state.scene_active=false;step(1000);step(1000);assert(readyCalls==0,'inactive menu')
state.scene_active=true;step(1000);assert(readyCalls==0,'first stable sample only');state.generation=2;step(1000);assert(readyCalls==0,'generation resets stability')
step(100);assert(readyCalls==0,'rate limited');step(500);assert(readyCalls==1 and viewportCalls==1 and directorCalls==1,'bounded identity observation')
vi.GetID=-5;ready=false;step(500);assert(readyCalls==2 and log[#log]:find('ready=false',1,true),'invalid identity reported not ready')
state.scene='CHAPTER';event({type='scene_end',frame=ticks,arg=''});step(1000);assert(readyCalls==2,'leave menu does not probe')
state.scene='MENU';state.generation=3;ready=true;vi.GetID=-1;event({type='scene',frame=ticks,arg='MENU'});step(1000);assert(readyCalls==2,'reentry requires stability')
for i=1,100 do step(500) end
assert(readyCalls==12 and viewportCalls==12 and directorCalls==12,'global camera budget')
for i=1,100 do event({type='scene_start',frame=ticks,arg='x'}) end
assert(#log<=29,'event log cap')
unload();local n=#log;step(500);event({type='scene_end'});assert(#log==n and readyCalls==12,'unload inert')
print('PASS menu identity, boot, stability, timing, invalid values, reentry, caps and unload')