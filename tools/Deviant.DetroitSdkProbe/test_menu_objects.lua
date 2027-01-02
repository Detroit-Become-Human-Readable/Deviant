-- Synthetic Lua 5.1 fixture; never loaded into Detroit.
local path=assert(arg[1])
local frame,event,unload
local now,tick,calls,observations=0,0,0,{}
local booting=true
local state={scene='MENU',scene_active=true,generation=11}
local menu,chloe,svc=newproxy(true),newproxy(true),newproxy(true)
QDScript={GAME_ENGINE_SERVICE={['']=svc},GO_43b016967f223e11={['']=menu},GO_46891d9df42f14a7={['']=chloe}}
local registered,active,throw=false,false,false
CppCall=function(receiver,method,object)
    assert(receiver==svc and (object==menu or object==chloe),'unknown receiver')
    calls=calls+1
    if throw then error('fixture native call refusal') end
    if method=='IsObjectRegistered' then return registered end
    assert(method=='IsObjectActivated' and registered,'unexpected call')
    return active
end
DBH={
    Game={Flow={GetState=function() return state end},OnEvent=function(f) event=f end},
    Perf={GetTimeMs=function() return now end},GetFrame=function() return tick end,
    IsBooting=function() return booting end,OnFrame=function(f) frame=f end,
    OnUnload=function(f) unload=f end,Log=function(s) observations[#observations+1]=s end
}
assert(loadfile(path))()
assert(frame and event and unload and calls==0 and #observations==0)
local function step(ms) now=now+ms;tick=tick+1;frame() end
step(500);assert(calls==0,'boot gate')
booting=false;state.scene='NOT MENU';step(1000);step(1000);assert(calls==0,'menu gate')
state.scene='MENU';state.scene_active=false;step(1000);assert(calls==0,'inactive scene')
state.scene_active=true;step(1000);assert(calls==0,'initial settle')
state.generation=12;step(500);assert(calls==0,'generation settle')
step(100);assert(calls==0,'interval gate')
step(500);assert(calls==2 and observations[#observations]:find('registered=false active=unknown',1,true))
registered=true;active=true
step(500);assert(calls==6 and observations[#observations]:find('registered=true active=true',1,true))
-- A missing holder is not a false registration result and is not called.
QDScript.GO_43b016967f223e11=nil;step(500);assert(calls==8 and observations[#observations-1]:find('unavailable',1,true))
QDScript.GO_43b016967f223e11={['']=menu}
event({type='scene_end'});state.scene='CHAPTER';step(500);assert(calls==8)
event({type='scene_start'});state.scene='MENU';state.generation=13;step(500);assert(calls==8)
throw=true;step(500);assert(calls==9 and observations[#observations]:find('read-error',1,true))
for i=1,20 do step(500) end
assert(calls==9,'stop on first error')
unload();step(500);assert(calls==9,'unload inert')
-- Successful complete run has a hard global cap even across many callbacks.
calls=0;observations={};throw=false;registered=true;active=true;state.generation=21
assert(loadfile(path))()
for i=1,30 do step(500) end
assert(calls==16 and #observations==8,'global sample cap')
event({type='scene_end'});state.generation=22;event({type='scene_start'});step(500);step(500)
assert(calls==16,'reentry cannot renew global cap')
-- Non-boolean native responses are not mistaken for evidence.
calls=0;observations={}
CppCall=function() calls=calls+1;return 1 end
assert(loadfile(path))();step(500);step(500);step(500)
assert(calls==1 and observations[1]:find('read-error',1,true),'invalid native result stops')
print('PASS exact authored menu holders, registration-before-activation, unavailable, settle, caps, invalid response, error and unload guards')
