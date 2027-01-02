-- Read-only, opt-in diagnostic for the pinned DetroitSDK 0.14.16 surface.
-- This file is not part of the default Deviant application or automatically loaded.
-- Never call arbitrary recovered CppCall handlers or mutate the scene.
local maxSamples, maxEvents, intervalMs = 12, 16, 500
local samples, events, stableGeneration, stableFrame = 0, 0, nil, nil
local nextAt, stopped = 0, false
local flow, camera = DBH.Game.Flow, DBH.Game.Camera
local function number(v)
    return type(v)=='number' and v==v and v~=math.huge and v~=-math.huge
end
local function scalar(v)
    if number(v) then return tostring(v) end
    if type(v)=='string' then return (v:sub(1,80):gsub('[%c]','?')) end
    return 'unavailable'
end
local function identity(t)
    if type(t)~='table' then return 'unavailable' end
    return scalar(t.GetName)..'/'..scalar(t.GetType)..'/'..scalar(t.GetID)
end
local function invalidate() stableGeneration=nil;stableFrame=nil end
DBH.Game.OnEvent(function(e)
    if stopped or type(e)~='table' then return end
    if e.type=='scene' or e.type=='scene_start' or e.type=='scene_end' then
        invalidate()
        if events<maxEvents then
            events=events+1
            DBH.Log('DeviantMenuProbe event='..e.type..' frame='..scalar(e.frame)..' menu='..tostring(e.arg=='MENU'))
        end
    end
end)
DBH.OnFrame(function()
    if stopped or samples>=maxSamples or DBH.IsBooting() then return end
    local now, frame = DBH.Perf.GetTimeMs(), DBH.GetFrame()
    if not number(now) or not number(frame) or now<0 or frame<0 then invalidate();return end
    if now<nextAt then return end
    nextAt=now+intervalMs
    local s=flow.GetState()
    if type(s)~='table' or s.scene~='MENU' or s.scene_active~=true or not number(s.generation) then
        invalidate();return
    end
    if stableGeneration~=s.generation or not stableFrame or frame<=stableFrame then
        stableGeneration=s.generation;stableFrame=frame;return
    end
    stableFrame=frame
    samples=samples+1
    -- SDK resolves and caches a validated viewport/director pair per frame.
    -- Do not call position/FOV: its documented gate is not yet proven in MENU.
    local ok, ready, vi, di=pcall(function()
        return camera.IsReady(),camera.GetViewportInfo(),camera.GetDirectorInfo()
    end)
    if not ok then
        DBH.Log('DeviantMenuProbe sample='..samples..' identity-error')
        stopped=true;invalidate();return
    end
    local identityReady=ready==true and type(vi)=='table' and vi.GetType==4003 and vi.GetID==-1 and
        type(di)=='table' and di.GetType==4204 and type(di.GetName)=='string' and #di.GetName>0
    DBH.Log('DeviantMenuProbe sample='..samples..' frame='..scalar(frame)..' generation='..scalar(s.generation)..
        ' ready='..tostring(identityReady)..' view='..identity(vi)..' director='..identity(di))
end)
DBH.OnUnload(function()
    if stopped then return end
    stopped=true;invalidate()
    DBH.Log('DeviantMenuProbe unload samples='..samples..' events='..events)
end)