import {normalizeSide,parseGuide,parseOffset} from './routing.mjs';
// A bounded projection for display only. The archive document remains in the native host.
export const ORIGIN = 'https://deviant-flowchart.invalid';
export const VERSION = 1;
export const sides = ['top', 'right', 'bottom', 'left'];
const token = x => typeof x === 'string' && x.length > 0 && x.length <= 160;
const text = x => typeof x === 'string' && x.length <= 2048 ? x : null;
const coord = x => typeof x === 'number' && Number.isFinite(x) && Math.abs(x) <= 1e7;
const extent = x => typeof x === 'number' && Number.isFinite(x) && x > 0 && x <= 20000;
const thumb = x => typeof x === 'string' && /^https:\/\/deviant-flowchart\.invalid\/thumb\/[a-f0-9]{64}$/.test(x) ? x : null;
const color = x => typeof x === 'string' && /^#[0-9a-f]{6}([0-9a-f]{2})?$/i.test(x);
function graph(message) {
  if (!token(message.session) || !Array.isArray(message.nodes) || message.nodes.length > 20000 ||
      !Array.isArray(message.edges) || message.edges.length > 50000) return null;
  const ids = new Set(), edgeIds = new Set(), nodes = [], edges = [], byId=new Map();
  for (const n of message.nodes) {
    if (!n || !token(n.id) || ids.has(n.id) || !coord(n.x) || !coord(n.y)) return null;
    ids.add(n.id);
    const variant = ['checkpoint','group','event'].includes(n.variant) ? n.variant : 'event';
    const dimensions = {width:extent(n.width)?n.width:variant==='checkpoint'?180:142,height:extent(n.height)?n.height:variant==='checkpoint'?136:62,
      zIndex:variant==='group'?-1:1};
    const node={ id:n.id, position:{x:n.x,y:n.y}, ...dimensions, type:'story', data:{
      variant,parentId:token(n.parentId)?n.parentId:null,nativeGeometry:extent(n.anchorWidth)&&extent(n.anchorHeight),anchorWidth:extent(n.anchorWidth)?n.anchorWidth:dimensions.width,anchorHeight:extent(n.anchorHeight)?n.anchorHeight:dimensions.height,label:text(n.label) ?? n.id, localized:n.localized === true,
      labelOrigin:['localized','stored','variable','identifier'].includes(n.labelOrigin)?n.labelOrigin:'identifier',
      kind:text(n.kind) ?? 'Event', image:thumb(n.image), imageExpected:n.imageExpected === true,imageState:['loaded','deferred','failed','unavailable'].includes(n.imageState)?n.imageState:'unavailable'
    }};
    nodes.push(node);byId.set(n.id,node);
  }
  // Option IDs are authored endpoints. Their owning cards supply the React Flow
  // node IDs only; an option never acquires a made-up canvas position.
  const options=new Map();
  if(message.choices!==undefined){
    if(!Array.isArray(message.choices)||message.choices.length+nodes.length>20000)return null;
    for(const c of message.choices){
      const parent=byId.get(c?.parentId);
      // React Flow measures handles with an attribute selector containing the node ID.
      if(!parent||/["\\\u0000-\u001f]/.test(parent.id)||parent.data.kind!=='Choice'||parent.data.variant!=='event'||
        !token(c.id)||ids.has(c.id)||!text(c.label))return null;
      ids.add(c.id);
      const rows=parent.data.choices??=[];
      const row={id:c.id,label:c.label,variable:text(c.variable),parentId:parent.id,index:rows.length,
        hasStoryLink:c.hasStoryLink===true,connected:false};
      rows.push(row);options.set(c.id,row);
    }
  }
  for (const e of message.edges) {
    if (!e || !token(e.id) || edgeIds.has(e.id) || !ids.has(e.source) || !ids.has(e.target)) return null;
    edgeIds.add(e.id);
    const sourceSide=normalizeSide(e.sourceSide),targetSide=normalizeSide(e.targetSide);
    const sourceHandle=sourceSide?'out-'+sourceSide:undefined,targetHandle=targetSide?'in-'+targetSide:undefined;
    const guides=parseGuide(e.anchors),originOffset=parseOffset(e.offsetOrigin),targetOffset=parseOffset(e.offsetTarget);
    const sourceOption=options.get(e.source),targetOption=options.get(e.target);
    const sourceNode=byId.get(sourceOption?.parentId??e.source),targetNode=byId.get(targetOption?.parentId??e.target);
    if(sourceOption)sourceOption.connected=true;
    if(targetOption)targetOption.connected=true;
    const valid=!!sourceSide&&!!targetSide&&guides!==null&&originOffset!==null&&targetOffset!==null;
    edges.push({id:e.id,source:sourceNode.id,target:targetNode.id,sourceHandle,targetHandle,type:'guided',
      data:{anchorResolved:valid,sourceSide,targetSide,guides,originOffset,targetOffset,sourceOption,targetOption,
        sourceWidth:sourceNode.data.anchorWidth,sourceHeight:sourceNode.data.anchorHeight,targetWidth:targetNode.data.anchorWidth,targetHeight:targetNode.data.anchorHeight}});
  }
  return {session:message.session,nodes,edges,selectedId:ids.has(message.selectedId)?message.selectedId:null};
}
// Choose ports after layout: compact mode derives its own approach sides.
export function withOptionPorts(graph){
  const ports=new Map();
  const edges=graph.edges.map((edge,i)=>{
    const {sourceOption,targetOption,sourceSide,targetSide,originOffset,targetOffset,compact}=edge.data;
    if(!sourceOption&&!targetOption)return edge;
    const from=sourceOption?.id??edge.source,to=targetOption?.id??edge.target;
    const routed={...edge,ariaLabel:'Story link from '+from+' to '+to,
      domAttributes:{'data-story-source':from,'data-story-target':to}};
    function attach(row,type,side,offset){
      if(!row)return;
      const id='option-'+type+'-'+i;
      if(!ports.has(row.parentId))ports.set(row.parentId,[]);
      ports.get(row.parentId).push({id,type,side,index:row.index,option:row.id,offset:compact?0:offset??0});
      routed[type+'Handle']=id;
    }
    attach(sourceOption,'source',sourceSide??'right',originOffset);
    attach(targetOption,'target',targetSide??'left',targetOffset);
    return routed;
  });
  if(!ports.size)return graph;
  const nodes=graph.nodes.map(n=>ports.has(n.id)?{...n,data:{...n.data,choicePorts:ports.get(n.id)}}:n);
  return {...graph,nodes,edges};
}
export function relatedEdge(edge,selection){
  return edge.source===selection||edge.target===selection||
    edge.data.sourceOption?.id===selection||edge.data.targetOption?.id===selection;
}
export function navigationItems(nodes,search){
  const q=search.trim().toLocaleLowerCase(),items=[];
  for(const n of nodes){
    items.push({id:n.id,label:n.data.label,kind:n.data.kind,parent:n});
    for(const c of n.data.choices??[])items.push({...c,kind:'Choice option',parent:n});
  }
  return items.filter(n=>!q||[n.label,n.kind,n.id,n.variable??''].some(x=>x.toLocaleLowerCase().includes(q)));
}
export function parseHostMessage(m) {
  if (!m || m.version !== VERSION) return null;
  if (m.type === 'graph') { const g=graph(m); return g ? {type:'graph',...g} : null; }
  if (m.type === 'appearance') {
    if (m.theme !== 'light' && m.theme !== 'dark' && m.theme !== 'contrast') return null;
    const palette = {};
    for (const key of ['foreground','surface','border','accent','muted','focus','selection','selectionForeground'])
      if (color(m.palette?.[key])) palette[key] = m.palette[key];
    return {type:'appearance',theme:m.theme,reducedMotion:m.reducedMotion===true,palette};
  }
  return null;
}
export const emptyGraph = {session:null,nodes:[],edges:[]};
export function outbound(type, session, id, rect) {
  if (type === 'ready') return {version:VERSION,type};
  if (!token(session) || (id !== null && !token(id))) return null;
  if (id===null && ['chartReady','panStart','panEnd','panCancel'].includes(type)) return {version:VERSION,type,session,id};
  if (type === 'selection') return {version:VERSION,type,session,id};
  if (type === 'hover' || type === 'selectedBounds') {
    if (id === null) return {version:VERSION,type,session,id,rect:null};
    if (!rect || ![rect.x,rect.y,rect.width,rect.height].every(coord) || rect.width<0 || rect.height<0) return null;
    return {version:VERSION,type,session,id,rect:{x:rect.x,y:rect.y,width:rect.width,height:rect.height}};
  }
  return null;
}

// React Flow also reports Fit, wheel zoom, minimap and programmatic moves.
// Arm only on the empty pane, then require an actual translated viewport.
export function paneGesture(send) {
  let press=null;
  function finish(cancel,id=press?.id) {
    if(!press || press.id!==id)return;
    const active=press.active;
    press=null;
    if(active)send(cancel?'panCancel':'panEnd');
  }
  return {
    down(e,pane,viewport) {
      finish(true);
      if(pane && viewport && e.isTrusted && e.isPrimary && e.button===0)
        press={id:e.pointerId,viewport,active:false};
    },
    move(e,v) {
      if(!press)return;
      const start=press.viewport;
      const drag=e?.isTrusted && ((e.type==='mousemove' && (e.buttons&1)) ||
        (e.type==='touchmove' && e.touches.length===1));
      if(!drag || v.zoom!==start.zoom){finish(true);return;}
      if(!press.active && (v.x!==start.x || v.y!==start.y)){
        press.active=true;
        send('panStart');
      }
    },
    up:id=>finish(false,id),
    cancel:()=>finish(true)
  };
}
