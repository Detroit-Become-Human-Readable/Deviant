import React, { memo, useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react';
import { createRoot } from 'react-dom/client';
import { ReactFlow, Controls, MiniMap, Panel, useReactFlow, useUpdateNodeInternals, Handle, Position, MarkerType, BaseEdge, getSmoothStepPath } from '@xyflow/react';
import '@xyflow/react/dist/style.css';
import './flowchart.css';
import { emptyGraph, navigationItems, outbound, paneGesture, parseHostMessage, relatedEdge, sides, withOptionPorts } from './contract.mjs';
import {projectedGuidePath,initialViewport} from './routing.mjs';
import {compactGraph} from './compact.mjs';

const nativeZoom=(w,h)=>Math.min(1,.7*Math.min((w||740)/1920,(h||600)/1080));
const position = { top:Position.Top,right:Position.Right,bottom:Position.Bottom,left:Position.Left };
const post = m => { if (m) window.chrome?.webview?.postMessage(m); };

function Thumb({data}) {
  const [failed, setFailed] = useState(false);
  useEffect(()=>setFailed(false),[data.image]);
  if (data.image && !failed) return <img className="node-image" alt="" src={data.image} draggable={false} onError={()=>setFailed(true)}/>;
  if (!data.imageExpected && !data.image) return null;
  const message=!failed&&data.imageState==='deferred'?'Preview not loaded':'Image unavailable'; return <div className="node-image missing" aria-label={message}><span>◇</span> {message}</div>;
}
const StoryNode = memo(function StoryNode({id,data,selected}) {
  const list=useRef(null),updateInternals=useUpdateNodeInternals();
  useLayoutEffect(()=>{
    const group=list.current,row=group?.querySelector('[aria-pressed="true"]');
    if(!row)return;
    if(row.offsetTop<group.scrollTop)group.scrollTop=row.offsetTop;
    else if(row.offsetTop+row.offsetHeight>group.scrollTop+group.clientHeight)
      group.scrollTop=row.offsetTop+row.offsetHeight-group.clientHeight;
  },[data.selectedChild,data.compact]);
  useLayoutEffect(()=>{
    const group=list.current,ports=data.choicePorts;
    if(!group||!ports?.length)return;
    const handles=group.parentElement.querySelectorAll('.choice-port');
    // Handles live outside the scrolling list. Pin clipped options to its near
    // edge until the user scrolls them back into view, including search jumps.
    const measure=()=>{
      const h=group.clientHeight,w=group.clientWidth;
      if(!h||!w)return;
      const clamp=(v,max)=>Math.min(max-2,Math.max(2,v));
      const offsets=ports.map(port=>{
        const row=group.children[port.index],height=row.offsetHeight;
        const center=row.offsetTop+height/2-group.scrollTop;
        const vertical=port.side==='top'||port.side==='bottom';
        const y=center+clamp(height/2+port.offset,height)-height/2;
        return {axis:vertical?'left':'top',value:vertical?group.offsetLeft+clamp(w/2+port.offset,w):group.offsetTop+clamp(y,h),
          clipped:center<0?'above':center>h?'below':'visible'};
      });
      offsets.forEach(({axis,value,clipped},i)=>{
        handles[i].style[axis]=value+'px';handles[i].dataset.clipped=clipped;
      });
      updateInternals(id);
    };
    measure();
    const observer=new ResizeObserver(measure);observer.observe(group);
    group.addEventListener('scroll',measure,{passive:true});
    return ()=>{observer.disconnect();group.removeEventListener('scroll',measure);};
  },[id,data.choicePorts,data.selectedChild,data.compact]);
  const mark = data.localized ? '' : data.labelOrigin==='stored'?'Stored label; translation not loaded':
    data.labelOrigin==='variable'?'Stored variable; translation not loaded':'Event identifier; translation not loaded';
  const handlers={onClick:()=>data.select(id),onMouseEnter:()=>data.hover(id),onMouseLeave:()=>data.hover(null),
    onFocus:()=>data.hover(id),onBlur:()=>data.hover(null),onKeyDown:e=>{
      if(e.key==='Enter'||e.key===' '){e.preventDefault();e.stopPropagation();data.select(id)}
      else if(e.key==='Escape'){e.stopPropagation();data.select(null)}
    }};
    const nativeCheckpoint=data.nativeGeometry&&!data.compact&&data.variant==='checkpoint';
  const portStyle=side=>nativeCheckpoint?(side==='left'?{left:0,top:286}:side==='right'?{left:data.anchorWidth,top:286,right:'auto'}:side==='top'?{left:data.anchorWidth/2,top:236}:{left:data.anchorWidth/2,top:336,bottom:'auto'}):undefined;
  const ports=sides.flatMap(side=>[
    <Handle key={'in-'+side} id={'in-'+side} type="target" position={position[side]} style={portStyle(side)} isConnectable={false}/>,
    <Handle key={'out-'+side} id={'out-'+side} type="source" position={position[side]} style={portStyle(side)} isConnectable={false}/>
  ]);
  const label=<span className="node-title">{data.label}{mark&&<small className="unresolved" aria-label={mark} title={mark}>·</small>}</span>;
  if(data.variant==='group'&&!data.compactGroup)return <div className="sandbox-zone">{ports}
    <button data-story-id={id} className={'sandbox-label'+(selected?' selected':'')} type="button" {...handlers} title={data.label}>
      <span className="node-kind">Story section</span>{label}
    </button></div>;
  if(data.choices?.length)return <article className={'story-card choice-card'+(data.compact?'':' native-glyph')+(selected?' selected':'')}
    data-story-id={id} aria-label={data.label}>
    {ports}
    {data.choicePorts?.map(p=><Handle key={p.id} id={p.id} type={p.type} position={position[p.side]}
      className="choice-port" data-option-id={p.option} isConnectable={false}/>)}
    <button type="button" className="choice-heading nodrag" {...handlers} title={data.label}
      aria-pressed={selected&&!data.selectedChild}>{label}</button>
    <div ref={list} className="choice-options nodrag nopan nowheel" role="group" aria-label="Options"
      onScroll={data.onScroll}>
      {data.choices.map(c=><button type="button" key={c.id} data-story-id={c.id}
        className={c.connected?'linked-option':'member-option'}
        title={c.label+' · Option of '+data.label+' · '+(c.connected?'Authored story link':c.hasStoryLink?'Story endpoint unavailable':'No authored story link')}
        aria-pressed={c.id===data.selectedChild}
        onPointerDown={e=>e.stopPropagation()}
        onClick={e=>{e.stopPropagation();data.select(c.id);}}
        onKeyDown={e=>{e.stopPropagation();if(e.key==='Escape')data.select(id);}}
        onMouseEnter={()=>data.hover(c.id)} onMouseLeave={()=>data.hover(id)}
        onFocus={()=>data.hover(c.id)} onBlur={()=>data.hover(null)}>{c.label}</button>)}
    </div>
  </article>;
  return <article className={'story-card '+data.variant+(data.nativeGeometry&&!data.compact?' native-glyph':'')+(data.nativeGeometry&&!data.compact&&data.kind==='Node'?' native-icon':'')+(selected?' selected':'')} style={nativeCheckpoint?{'--checkpoint-title':data.anchorWidth+'px'}:undefined} data-story-id={id} role="button" tabIndex={0}
    aria-label={data.kind+': '+data.label+(mark?' ('+mark+')':'')} aria-pressed={selected} title={data.label+(mark?' • '+mark:'')} {...handlers}>
    {ports}<Thumb data={data}/>
    <div className="card-label"><span className="kind-icon" aria-hidden="true">{data.variant==="checkpoint"?"◇":data.compactGroup?"▤":data.kind==="Choice"?"◆":data.kind==="Event"?"○":"·"}</span><div className="label-stack">{label}<span className="node-kind">{data.compactGroup?("Story section"):data.kind}</span></div></div>
  </article>;
});
const nodeTypes = {story:StoryNode};
function GuidedEdge({id,sourceX,sourceY,targetX,targetY,sourcePosition,targetPosition,data,markerEnd,style}) {
  // The row handle already includes its authored offset within the visible list.
  const routed=data.compact?null:projectedGuidePath({sourceX,sourceY,targetX,targetY,...data,
    originOffset:data.sourceOption&&data.originOffset!==null?0:data.originOffset,
    targetOffset:data.targetOption&&data.targetOffset!==null?0:data.targetOffset});
  const [fallback]=getSmoothStepPath({sourceX,sourceY,targetX,targetY,sourcePosition,targetPosition,borderRadius:6});
  return <BaseEdge id={id} path={routed??fallback} markerEnd={markerEnd} style={style}/>;
}
const edgeTypes={guided:GuidedEdge};

function GraphNavigator({nodes,selection,choose,reduced,mode,setMode}) {
  const {setCenter,fitView}=useReactFlow();
  const [search,setSearch]=useState('');
  const ordered=nodes.slice().sort((a,b)=>a.position.x-b.position.x||a.position.y-b.position.y);
  const start=ordered.find(n=>n.data.variant!=='group');
  const matches=navigationItems(ordered,search);
  const jump=id=>{
    const n=matches.find(item=>item.id===id)?.parent??ordered.find(n=>n.id===id);if(!n)return;
    const group=n.data.variant==='group'&&!n.data.compactGroup;
    setCenter(n.position.x+(group?Math.min(n.width/2,320):n.width/2),
      n.position.y+(group?Math.min(n.height/2,240):n.height/2),{zoom:n.id!==id?1.25:mode==="authored"?nativeZoom(document.querySelector(".flowchart")?.clientWidth,document.querySelector(".flowchart")?.clientHeight):.85,duration:reduced?0:150});
    choose(id);
  };
  return <Panel position="top-center" className="graph-nav"><div className="view-toggle" role="group" aria-label="Layout mode"><button type="button" aria-pressed={mode==="authored"} title="Original game positions and link guides, with derived turns to reach card ports" onClick={()=>setMode("authored")}>Authored</button><button type="button" aria-pressed={mode==="compact"} title="Derived arrangement for browsing only; original positions remain unchanged" onClick={()=>setMode("compact")}>Compact</button></div>
    <input aria-label="Find event" type="search" placeholder="Find event…" value={search} onChange={e=>setSearch(e.target.value)}/>
    <select aria-label="Jump to event" data-flow-jump value="" onChange={e=>jump(e.target.value)}>
      <option value="">Jump to event ({matches.length})</option>
      {matches.map(n=><option key={n.id} value={n.id}>{n.label} · {n.kind}{n.parent.id!==n.id?' · '+n.parent.data.label:''}
        {n.connected===false?(n.hasStoryLink?' · Endpoint unavailable':' · No story link'):''}</option>)}
    </select>
    <div className="graph-nav-buttons">
      <button type="button" onClick={()=>start&&jump(start.id)} disabled={!start}>Start</button>
      <button type="button" onClick={()=>fitView({padding:.14,maxZoom:.9,duration:reduced?0:150})}>Fit all</button>
      <button type="button" disabled={!selection} onClick={()=>selection&&fitView({nodes:[{id:selection}],padding:.22,maxZoom:.9,duration:reduced?0:150})}>Fit selection</button>
    </div>
  </Panel>;
}

function App() {
  const [graph,setGraph] = useState(emptyGraph), [selection,select] = useState(null), [mode,setMode] = useState("authored");
  const [appearance,setAppearance] = useState({theme:'dark',reducedMotion:false,palette:{}});
  const hovered = useRef(null), selected = useRef(null), frame = useRef(0), root = useRef(null), current = useRef(graph);
  const flow=useRef(null), announced=useRef(null);
  const gesture=useMemo(()=>paneGesture(type=>post(outbound(type,graph.session,null))),[graph.session,mode]);
  useEffect(()=>{
    const release=e=>gesture.up(e.pointerId);
    const cancel=gesture.cancel;
    window.addEventListener('pointerup',release,true);
    window.addEventListener('pointercancel',cancel,true);
    window.addEventListener('blur',cancel);
    document.addEventListener('visibilitychange',cancel);
    return ()=>{
      window.removeEventListener('pointerup',release,true);
      window.removeEventListener('pointercancel',cancel,true);
      window.removeEventListener('blur',cancel);
      document.removeEventListener('visibilitychange',cancel);
      cancel();
    };
  },[gesture]);
  useEffect(()=>{current.current=graph;},[graph]);
  const bounds = useCallback(id=>{
    if (!id || !root.current) return null;
    const element=Array.from(root.current.querySelectorAll('[data-story-id]')).find(e=>e.dataset.storyId===id);
    if (!element) return null;
    const r=element.getBoundingClientRect();
    return {x:r.x,y:r.y,width:r.width,height:r.height};
  },[]);
  const scheduleBounds = useCallback(()=>{
    if(frame.current)return;
    frame.current=requestAnimationFrame(()=>{
      frame.current=0;
      const session=current.current.session;
      for(const [type,id] of [['hover',hovered.current],['selectedBounds',selected.current]]) {
        const r=bounds(id);
        post(outbound(type,session,r?id:null,r));
      }
    });
  },[bounds]);
  useEffect(()=>{scheduleBounds();},[graph,scheduleBounds]);
  const choose=useCallback(id=>{
    if(selected.current===id)return;
    selected.current=id;select(id);post(outbound('selection',current.current.session,id));scheduleBounds();
  },[scheduleBounds]);
  useEffect(()=>{
    const receive=event=>{
      const m=parseHostMessage(event.data);
      if(!m)return;
      if(m.type==='graph'){
        current.current=m; hovered.current=null; selected.current=m.selectedId; select(m.selectedId); setGraph(m);
      }else if(m.type==='appearance')setAppearance(m);
    };
    window.chrome?.webview?.addEventListener('message',receive);
    post(outbound('ready'));
    const resize=new ResizeObserver(scheduleBounds);
    resize.observe(root.current);
    return ()=>{window.chrome?.webview?.removeEventListener('message',receive); resize.disconnect();cancelAnimationFrame(frame.current);};
  },[scheduleBounds]);
  const hover=useCallback(id=>{hovered.current=id;scheduleBounds();},[scheduleBounds]);
  const display=useMemo(()=>withOptionPorts(mode==="compact"?compactGraph(graph):graph),[mode,graph]);
  const width=root.current?.clientWidth,height=root.current?.clientHeight;
  const focused=selection&&display.nodes.find(n=>n.id===selection||n.data.choices?.some(c=>c.id===selection)),zoom=mode==="compact"?.85:display.nodes.some(n=>n.data.nativeGeometry)?nativeZoom(width,height):.9;
  const parentSelection=focused?.id??null;
  const defaultViewport=focused?{x:(width||740)/2-(focused.position.x+Math.min(focused.width/2,320))*zoom,y:(height||600)/2-(focused.position.y+Math.min(focused.height/2,240))*zoom,zoom}:initialViewport(display.nodes,display.edges,width,height,zoom);
  const edgeColor=appearance.theme==='light'?'#376b98':'#8dbbdf';
  const style={};
  for(const [key,value] of Object.entries(appearance.palette))style['--host-'+key]=value;
  return <section ref={root} className={'flowchart '+appearance.theme+' '+mode} data-reduced={appearance.reducedMotion} style={style}
    onPointerDownCapture={e=>gesture.down(e,e.target.classList.contains('react-flow__pane'),flow.current?.getViewport())}>
    {graph.session===null ? <div className="empty">Select a chapter to browse its flowchart.</div> : <ReactFlow
      key={graph.session+"-"+mode} colorMode={appearance.theme==='light'?'light':'dark'}
      nodes={display.nodes.map(n=>({...n,style:n.data.variant==='group'&&!n.data.compactGroup?{pointerEvents:'none'}:undefined,
        data:{...n.data,select:choose,hover,onScroll:scheduleBounds,selectedChild:n.id===parentSelection&&selection!==n.id?selection:null},
        selected:n.id===parentSelection}))}
      edges={display.edges.map(e=>({...e,markerEnd:{type:MarkerType.ArrowClosed,color:edgeColor},className:(e.data.compact?'compact-edge':e.data.anchorResolved?'authored-edge':'unresolved-edge')+(selection?relatedEdge(e,selection)?' related-edge':' dim-edge':'')}))}
      nodeTypes={nodeTypes} edgeTypes={edgeTypes} nodesDraggable={false} nodesConnectable={false} nodesFocusable={false}
      edgesFocusable={false} edgesReconnectable={false} zIndexMode="manual" elevateNodesOnSelect={false} elementsSelectable selectionOnDrag={false}
      deleteKeyCode={null} multiSelectionKeyCode={null} defaultViewport={defaultViewport} fitViewOptions={{padding:0.14,maxZoom:1}}
      minZoom={0.025} maxZoom={2} onMove={(e,v)=>{gesture.move(e,v);scheduleBounds();}} onMoveEnd={scheduleBounds}
      onNodeClick={(_,n)=>choose(n.id)} onNodeMouseEnter={(_,n)=>{hovered.current=n.id;scheduleBounds();}}
      onNodeMouseLeave={()=>{hovered.current=null;scheduleBounds();}} onPaneClick={()=>choose(null)}
      onNodesChange={changes=>{const next=changes.find(c=>c.type==='select'&&c.selected);if(next)choose(next.id);}}
      onInit={instance=>{
        flow.current=instance;
        scheduleBounds();
        requestAnimationFrame(()=>{
          if(current.current.session===graph.session && graph.nodes.length && announced.current!==graph.session){
            announced.current=graph.session;
            post(outbound('chartReady',graph.session,null));
          }
        });
      }} proOptions={{hideAttribution:false}}>
      <GraphNavigator nodes={display.nodes} selection={parentSelection} choose={choose} reduced={appearance.reducedMotion} mode={mode} setMode={setMode}/><Controls showInteractive={false} position="bottom-left"/>
      <MiniMap pannable zoomable position="bottom-right" nodeColor={n=>n.data.variant==='group'?'#63758a':edgeColor} nodeStrokeWidth={1}/>
    </ReactFlow>}
  </section>;
}
createRoot(document.getElementById('root')).render(<App/>);
