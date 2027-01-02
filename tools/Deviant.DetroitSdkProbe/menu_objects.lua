-- Optional second-stage exact-build read-only diagnostic. Do not include in
-- the first SDK bootstrap candidate; qualify the menu/camera baseline first.
-- Native call shapes were independently confirmed in shipped Lua. No object
-- allocation, writes, context creation, handle caching or arbitrary calls.
local flow=DBH.Game.Flow
local targets={
    {label='MENU',key='GO_43b016967f223e11'},
    {label='Chloe',key='GO_46891d9df42f14a7'}
}
local stopped, samples, generation, lastFrame, nextAt=false,0,nil,nil,0
local function finite(v)
    return type(v)=='number' and v==v and v~=math.huge and v~=-math.huge
end
local function invalidate() generation=nil;lastFrame=nil end
local function holder(key)
    if type(QDScript)~='table' then return nil end
    local context=QDScript[key]
    if type(context)~='table' then return nil end
    local value=context['']
    -- The diagnostic refuses unqualified handle representations.
    if type(value)~='userdata' then return nil end
    return value
end
DBH.Game.OnEvent(function(e)
    if stopped or type(e)~='table' then return end
    if e.type=='scene' or e.type=='scene_start' or e.type=='scene_end' or
        e.type=='subscene_start' or e.type=='subscene_end' or e.type=='chapter' or e.type=='checkpoint' then invalidate() end
end)
DBH.OnFrame(function()
    if stopped or samples>=4 or DBH.IsBooting() then return end
    local now,frame=DBH.Perf.GetTimeMs(),DBH.GetFrame()
    if not finite(now) or not finite(frame) or now<0 or frame<0 then invalidate();return end
    if now<nextAt then return end
    nextAt=now+500
    local s=flow.GetState()
    if type(s)~='table' or s.scene~='MENU' or s.scene_active~=true or not finite(s.generation) then invalidate();return end
    if generation~=s.generation or not lastFrame or frame<=lastFrame then generation=s.generation;lastFrame=frame;return end
    lastFrame=frame;samples=samples+1
    for _,target in ipairs(targets) do
        local ok,registered,active=pcall(function()
            local svc,object=holder('GAME_ENGINE_SERVICE'),holder(target.key)
            if not svc or not object or type(CppCall)~='function' then return nil,nil end
            local r=CppCall(svc,'IsObjectRegistered',object)
            if type(r)~='boolean' then error('invalid-registration-result') end
            if not r then return false,nil end
            local a=CppCall(svc,'IsObjectActivated',object)
            if type(a)~='boolean' then error('invalid-activation-result') end
            return true,a
        end)
        local prefix='DeviantMenuObjects sample='..samples..' target='..target.label
        if not ok then
            DBH.Log(prefix..' read-error')
            stopped=true;invalidate();return
        elseif registered==nil then DBH.Log(prefix..' unavailable')
        else
            local a=active==nil and 'unknown' or tostring(active)
            DBH.Log(prefix..' registered='..tostring(registered)..' active='..a)
        end
    end
end)
DBH.OnUnload(function() stopped=true;invalidate() end)
