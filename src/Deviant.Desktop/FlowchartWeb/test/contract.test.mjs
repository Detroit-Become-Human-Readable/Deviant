import test from 'node:test'; import assert from 'node:assert/strict';
import {normalizeSide,parseGuide,projectedGuidePath,initialViewport} from '../src/routing.mjs';
import {parseHostMessage,outbound,paneGesture,navigationItems,withOptionPorts,relatedEdge} from '../src/contract.mjs';
test('flowchart signals are session scoped and carry no media or node commands',()=>{
 for(const type of ['chartReady','panStart','panEnd','panCancel']){
   assert.deepEqual(outbound(type,'graph',null),{version:1,type,session:'graph',id:null});
   assert.equal(outbound(type,'',null),null);
   assert.equal(outbound(type,'graph','node'),null);
 }
 assert.equal(outbound('play','graph',null),null);
});
const down={pointerId:3,button:0,isPrimary:true,isTrusted:true},move={type:'mousemove',buttons:1,isTrusted:true};
const view={x:10,y:22,zoom:.5}, translated={...view,x:14};
test('a real translated drag starts once and ends only on the matching release',()=>{
 const signals=[],g=paneGesture(type=>signals.push(type));
 g.down(down,true,view);g.move(move,view);g.up(3);
 assert.deepEqual(signals,[]);
 g.down(down,true,view);g.move(move,translated);g.move(move,view);g.up(4);
 assert.deepEqual(signals,['panStart']);
 g.up(3);g.up(3);g.cancel();
 assert.deepEqual(signals,['panStart','panEnd']);
 g.down(down,true,view);g.move(move,translated);g.cancel();g.up(3);
 assert.deepEqual(signals.slice(2),['panStart','panCancel']);
});
test('Fit, minimap, wheel, pinch and programmatic movement never start pan playback',()=>{
 const signals=[],g=paneGesture(type=>signals.push(type));
 g.move(null,translated);g.down(down,false,view);g.move(move,translated);g.up(3);
 for(const e of [null,{...move,type:'wheel'},{...move,isTrusted:false},{...move,buttons:0},
    {isTrusted:true,type:'touchmove',touches:[{},{}]}]){
   g.down(down,true,view);g.move(e,translated);g.up(3);
 }
 g.down(down,true,view);g.move(move,{...translated,zoom:.6});g.up(3);
 assert.deepEqual(signals,[]);
});
const graph={version:1,type:'graph',session:'fixture',nodes:[{id:'A',x:2,y:4,label:'Event',localized:true},{id:'B',x:10,y:20,imageExpected:true,image:'https://external.invalid/image'}],edges:[{id:'edge',source:'A',target:'B',sourceSide:'right',targetSide:'left'}]};
test('accept authored positions and exact anchor, omit untrusted image and unknown fields',()=>{
 const parsed=parseHostMessage({...graph,sourceXml:'MUST NOT PASS'});
 assert.equal(parsed.nodes[0].position.x,2); assert.equal(parsed.nodes[1].data.image,null);
 assert.equal(parsed.edges[0].sourceHandle,'out-right');assert.equal(parsed.sourceXml,undefined);
});
test('reject duplicate ids, broken endpoints, nonfinite required position',()=>{
 assert.equal(parseHostMessage({...graph,nodes:[graph.nodes[0],graph.nodes[0]]}),null);
 assert.equal(parseHostMessage({...graph,edges:[{...graph.edges[0],target:'C'}]}),null);
 assert.equal(parseHostMessage({...graph,nodes:[{...graph.nodes[0],x:Infinity},graph.nodes[1]]}),null);
});
test('unsupported optional anchor receives unresolved state, local exact thumb accepted',()=>{
 const m=parseHostMessage({...graph,nodes:[{...graph.nodes[0],image:'https://deviant-flowchart.invalid/thumb/'+'a'.repeat(64)},graph.nodes[1]],edges:[{...graph.edges[0],targetSide:'unexpected'}]});
 assert.ok(m.nodes[0].data.image);assert.equal(m.edges[0].data.anchorResolved,false);
});
test('appearance and outbound bridge are allowlisted and read-only',()=>{
 assert.deepEqual(parseHostMessage({version:1,type:'appearance',theme:'light',reducedMotion:true,palette:{accent:'#ff0000',surface:'url(https://evil.invalid)'}}).palette,{accent:'#ff0000'});
 assert.equal(outbound('write','fixture','A'),null);
 assert.equal(outbound('hover','fixture','A',{x:0,y:0,width:-1,height:0}),null);
 assert.deepEqual(outbound('selection','fixture','A'),{version:1,type:'selection',session:'fixture',id:'A'});
});

test('native up/down and additive guide segments preserve exact directions',()=>{
 const guides=parseGuide('50x%|-5yp|7zp');
 assert.deepEqual(guides,[{amount:50,axis:'x',percent:true},{amount:-5,axis:'y',percent:false},{amount:7,axis:'z',percent:false}]);
 assert.equal(normalizeSide('up'),'top');assert.equal(normalizeSide('down'),'bottom');
 const path=projectedGuidePath({sourceX:0,sourceY:0,targetX:100,targetY:100,sourceSide:'right',targetSide:'top',guides,originOffset:0,targetOffset:0,sourceWidth:142,sourceHeight:62,targetWidth:142,targetHeight:62});
 assert.match(path,/^M0\.00,0\.00 L50\.00,0\.00 L50\.00,-5\.00/);
 assert.ok(path.endsWith('L100.00,100.00'));
 assert.equal(parseGuide('unsupported'),null);
 assert.equal(projectedGuidePath({sourceSide:'right',targetSide:'top',guides:null,originOffset:0,targetOffset:0}),null);
});
test('01C balcony link retains both guides and enters the choice from below',()=>{
 // Positions relative to the top left of section 15, including the native -10 origin offset.
 const m=parseHostMessage({...graph,selectedId:'15',nodes:[
   {id:'15',variant:'group',x:0,y:0,width:1000,height:900,anchorWidth:1000,anchorHeight:900},
   {id:'16',parentId:'15',kind:'Choice',x:60,y:75,width:340,height:50,anchorWidth:340,anchorHeight:50}],
   edges:[{id:'link-12',source:'15',target:'16',sourceSide:'up',targetSide:'down',
     offsetOrigin:'-10',offsetTarget:'0',anchors:'-60yp|100x%'}]});
 const [edge]=m.edges;
 assert.deepEqual(m.edges.map(e=>[e.id,e.source,e.target,e.sourceHandle,e.targetHandle]),
   [['link-12','15','16','out-top','in-bottom']]);
 const path=projectedGuidePath({...edge.data,sourceX:500,sourceY:0,targetX:230,targetY:125});
 const points=path.split(' ').map(p=>p.slice(1).split(',').map(Number));
 assert.deepEqual(points.slice(0,3),[[490,0],[490,-60],[230,-60]]);
 assert.deepEqual(points.at(-1),[230,125]);
 assert.equal(points.at(-2)[0],230);
 assert.ok(points.at(-2)[1]>125,'arrow points up to the bottom port');
 for(let i=1;i<points.length;i++){
   const [x,y]=points[i-1],[u,v]=points[i];
   assert.ok(x===u||y===v);
   assert.ok(Math.max(x,u)<=60||Math.min(x,u)>=400||Math.max(y,v)<=75||Math.min(y,v)>=125,
     'segment outside the choice label: '+path);
 }
});
test('vertical tail respects a top offset and leaves a correctly facing approach alone',()=>{
 const input={sourceX:0,sourceY:200,targetX:250,targetY:50,sourceSide:'bottom',targetSide:'top',
   guides:[],originOffset:0,targetOffset:-5,sourceWidth:1000,sourceHeight:900,targetWidth:340,targetHeight:50};
 const path=projectedGuidePath(input);
 const points=path.split(' ').map(p=>p.slice(1).split(',').map(Number));
 assert.deepEqual(points.at(-1),[245,50]);
 assert.equal(points.at(-2)[0],245);
 assert.ok(points.at(-2)[1]<50,'arrow points down to the top port');
 assert.equal(projectedGuidePath({...input,sourceY:0}),'M0.00,0.00 L0.00,20.00 L245.00,20.00 L245.00,50.00');
});
test('sandbox layer behind cards, stored fallback and native anchors are readable',()=>{
 const m=parseHostMessage({...graph,nodes:[{...graph.nodes[0],variant:'group',width:1000,height:900,labelOrigin:'stored'},{...graph.nodes[1],variant:'event',label:'Open door',labelOrigin:'stored'}],
  edges:[{...graph.edges[0],sourceSide:'up',targetSide:'down',anchors:'25x%'}]});
 assert.equal(m.nodes[0].zIndex,-1);assert.equal(m.nodes[1].zIndex,1);
 assert.equal(m.nodes[1].data.label,'Open door');assert.equal(m.edges[0].sourceHandle,'out-top');assert.equal(m.edges[0].targetHandle,'in-bottom');
});

test('initial viewport favors first connected readable cluster, not isolated root or fit-all',()=>{
 const nodes=[{id:'start',position:{x:0,y:0},width:142,height:62,data:{variant:'event'}},
  {id:'a',position:{x:1000,y:0},width:142,height:62,data:{variant:'event'}},
  {id:'b',position:{x:1220,y:0},width:142,height:62,data:{variant:'event'}},
  {id:'c',position:{x:1220,y:150},width:142,height:62,data:{variant:'event'}}];
 const viewport=initialViewport(nodes,[{source:'a',target:'b'},{source:'b',target:'c'}],740,600);
 assert.equal(viewport.zoom,.9);assert.ok(viewport.x< -400);
});

import {compactGraph} from '../src/compact.mjs';
test('choice membership is searchable and selectable without inventing nodes or story edges',()=>{
 const base={version:1,type:'graph',session:'fixture',nodes:[
   {id:'a',x:77,y:12,kind:'Choice',width:340,height:50},{id:'b',x:100,y:500,kind:'Event'}],
   edges:[{id:'1',source:'a',target:'b'}],selectedId:'c7'};
 const choices=Array.from({length:8},(_,i)=>({id:'c'+i,parentId:'a',label:'Option '+i,variable:'KEY_'+i}));
 const off=parseHostMessage(base),on=parseHostMessage({...base,choices});
 assert.equal(off.selectedId,null);assert.equal(on.selectedId,'c7');
 assert.deepEqual(on.edges,off.edges);
 assert.deepEqual(on.nodes.map(({data,...n})=>n),off.nodes.map(({data,...n})=>n));
 assert.equal(navigationItems(off.nodes,'key_7').length,0);
 assert.equal(navigationItems(on.nodes,'KEY_7')[0].id,'c7');
 assert.equal(navigationItems(on.nodes,'option 7')[0].parent.id,'a');
 assert.deepEqual(navigationItems(on.nodes,'').map(i=>i.id),['a',...choices.map(c=>c.id),'b']);
 const compact=compactGraph({...on,edges:[]});
 assert.equal(compact.nodes[0].height,222);
 assert.ok(compact.nodes[0].position.y+222<=compact.nodes[1].position.y);
 assert.equal(on.nodes[0].height,50);
 for(const bad of [null,{},[null],[...choices,choices[0]],...[{id:'a'},{parentId:'b'},{parentId:'missing'},{label:''}].map(p=>[{...choices[0],...p}])])
   assert.equal(parseHostMessage({...base,choices:bad}),null);
 assert.equal(parseHostMessage({...base,edges:[{id:'2',source:'c1',target:'a'}]}),null);
 assert.equal(withOptionPorts(on).nodes[0].data.choicePorts,undefined);
 assert.ok(on.nodes[0].data.choices.every(c=>!c.connected));
});
test('explicit nested links preserve option identity, direction, offsets and guides in both layouts',()=>{
 const message={version:1,type:'graph',session:'nested',nodes:[
   {id:'a',x:0,y:0,kind:'Choice'},{id:'b',x:530,y:300,kind:'Choice'},{id:'c',x:960,y:0,kind:'Event'}],
   choices:[{id:'x',parentId:'a',label:'X'},{id:'y',parentId:'a',label:'Y'},{id:'z',parentId:'b',label:'Z'}],
   edges:[{id:'0',source:'a',target:'c',sourceSide:'right',targetSide:'left'},
     {id:'1',source:'x',target:'c',sourceSide:'right',targetSide:'left',offsetOrigin:'5',anchors:'20xp|40y%'},
     {id:'2',source:'y',target:'c',sourceSide:'right',targetSide:'left'},
     {id:'3',source:'c',target:'z',sourceSide:'down',targetSide:'up',offsetTarget:'7'},
     {id:'4',source:'y',target:'z',sourceSide:'right',targetSide:'left'}]};
 const graph=parseHostMessage(message);
 for(const layout of [graph,compactGraph(graph)]){
  const view=withOptionPorts(layout);
  assert.equal(view.nodes.length,3);
  assert.deepEqual(view.edges.map(e=>[e.id,e.data.sourceOption?.id??e.source,e.data.targetOption?.id??e.target]),
    message.edges.map(e=>[e.id,e.source,e.target]));
  assert.equal(view.edges[0],layout.edges[0]);
  assert.equal(view.edges[1].data.originOffset,5);
  assert.equal(view.edges[3].data.targetOffset,7);
  assert.deepEqual(view.edges[1].data.guides,parseGuide('20xp|40y%'));
  assert.notEqual(view.edges[1].sourceHandle,view.edges[2].sourceHandle);
  assert.deepEqual(view.edges.filter(e=>relatedEdge(e,'y')).map(e=>e.id),['2','4']);
  assert.deepEqual(view.edges.filter(e=>relatedEdge(e,'z')).map(e=>e.id),['3','4']);
  for(const e of view.edges)for(const end of ['source','target']){
    const row=e.data[end+'Option'];if(!row)continue;
    const ports=view.nodes.find(n=>n.id===e[end]).data.choicePorts;
    const p=ports.find(p=>p.id===e[end+'Handle']);
    assert.equal(p.option,row.id);assert.equal(p.type,end);assert.equal(p.side,e.data[end+'Side']);
  }
 }
 assert.equal(parseHostMessage({...message,choices:message.choices.slice(0,2)}),null);
 assert.equal(parseHostMessage({...message,choices:[...message.choices,{id:'m',parentId:'x',label:'bad'}]}),null);
});
test('compact preserves all IDs and exact story direction, deterministic in cycles and disconnected groups',()=>{
 const parsed=parseHostMessage({version:1,type:'graph',session:'fixture',nodes:[
  {id:'a',x:0,y:0},{id:'b',x:100,y:0,parentId:'g'},{id:'c',x:200,y:30,parentId:'g'},
  {id:'d',x:300,y:20,variant:'checkpoint'},{id:'g',x:110,y:10,variant:'group'},{id:'isolated',x:99,y:99}],
 edges:[{id:'1',source:'a',target:'b'},{id:'2',source:'b',target:'c'},{id:'3',source:'c',target:'b'},{id:'4',source:'c',target:'d'},{id:'5',source:'d',target:'d'}]});
 const before=JSON.stringify(parsed), laid=compactGraph(parsed), byId=new Map(laid.nodes.map(n=>[n.id,n]));
 assert.equal(JSON.stringify(parsed),before);
 assert.deepEqual(compactGraph(parsed),laid);
 assert.deepEqual(laid.nodes.map(n=>n.id),parsed.nodes.map(n=>n.id));
 assert.deepEqual(laid.edges.map(e=>[e.id,e.source,e.target]),parsed.edges.map(e=>[e.id,e.source,e.target]));
 assert.equal(byId.get('b').position.x,byId.get('c').position.x);
 assert.ok(byId.get('a').position.x<byId.get('b').position.x&&byId.get('c').position.x<byId.get('d').position.x);
 assert.equal(byId.get('g').data.memberCount,2);
 for(let i=0;i<laid.nodes.length;i++)for(let j=i+1;j<laid.nodes.length;j++){
  const a=laid.nodes[i],b=laid.nodes[j],x=a.position,y=b.position;
  assert.ok(x.x+a.width<=y.x||y.x+b.width<=x.x||x.y+a.height<=y.y||y.y+b.height<=x.y);
 }
});
