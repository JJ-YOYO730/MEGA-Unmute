'use strict';

// Keep every sentence, text selection and scroll target in the document. Only
// the much heavier button bars are windowed. Filtering, playback, export and
// assignments always use transcript data, never the set of mounted controls.
function initTranscriptRows() {
 const container=$('#lines'), mounted=new Set();
 const smallList=100, buffer=650;
 let order=[], entries=[], recording=null, query='', frame=0;
 const rich=i=>'<div class="lineControls">'+lineControls(i)+'</div>';
 function preview(i,height){
  const l=lines[i],candidate=!doc.readOnly&&l.advisoryId&&l.candidate;
  return '<button type="button" class="linePreview" style="height:'+(height||(candidate?59:28))+'px">'+
   escape(names[l.p]||'未命名')+' · '+(l.valid?time(l.a):'时间待核对')+(candidate?' · '+escape(candidate):'')+'</button>';
 }
 function mount(i){
  const entry=entries[i];
  if(!entry||mounted.has(i))return false;
  entry.head=rich(i);
  entry.el.firstElementChild.outerHTML=entry.head;
  mounted.add(i);
  return true;
 }
 function ensure(i){
  if(mount(i)){
   if(panel)markVisibleRows();
   schedule();
  }
  return entries[i]?.el;
 }
 // The body text stays laid out at its natural height, including soft wraps,
 // so a binary search works with mixed sentence lengths and font sizes.
 function indexAt(y){
  let lo=0,hi=order.length;
  while(lo<hi){
   const mid=(lo+hi)>>1;
   if(entries[order[mid]].el.getBoundingClientRect().bottom<y)lo=mid+1;
   else hi=mid;
  }
  return Math.min(lo,order.length-1);
 }
 function bookmark(){
  const top=list.getBoundingClientRect().top;
  const entry=entries[order[indexAt(top)]];
  return {y:list.scrollTop,uid:entry?.uid,offset:entry?entry.el.getBoundingClientRect().top-top:0};
 }
 function restore(mark){
  if(!mark){list.scrollTop=0;return}
  const i=mark.uid==null?-1:order.find(i=>entries[i].uid===mark.uid);
  if(i==null||i<0||mark.y===0)list.scrollTop=mark.y;
  else list.scrollTop+=entries[i].el.getBoundingClientRect().top-list.getBoundingClientRect().top-mark.offset;
 }
 function viewport(){
  if(order.length<=smallList||!doc)return;
  const view=list.getBoundingClientRect();
  if(!view.height)return;
  const anchor=entries[order[indexAt(view.top)]].el;
  const before=anchor.getBoundingClientRect().top;
  const start=indexAt(view.top-buffer),end=indexAt(view.bottom+buffer);
  const needed=new Set(order.slice(start,end+1));
  const retiring=[];
  // Read dimensions together before changing the DOM. Keep an active editor,
  // keyboard/menu target or playback row alive even during a long jump.
  for(const i of mounted){
   if(needed.has(i)||i===current||i===editing)continue;
   const el=entries[i].el;
   if(el.contains(document.activeElement)||el.contains(lastMenu)||el.querySelector('[data-voice-choice]:disabled'))continue;
   retiring.push([i,el.firstElementChild.getBoundingClientRect().height]);
  }
  for(const [i,height] of retiring){
   const entry=entries[i];
   entry.height=height;entry.head=preview(i,height);
   entry.el.firstElementChild.outerHTML=entry.head;
   entry.el.classList.remove('picked','anchorLine');
   mounted.delete(i);
  }
  let added=false;
  for(const i of needed)if(mount(i))added=true;
  if(added&&panel)markVisibleRows();
  if(added||retiring.length){
   // A narrow window can wrap a header onto another line. Keep the sentence
   // under the reader's eyes stationary as those controls are realized.
   const delta=anchor.getBoundingClientRect().top-before;
   if(Math.abs(delta)>.5)list.scrollTop+=delta;
  }
 }
 function schedule(){
  if(!frame&&order.length>smallList)frame=requestAnimationFrame(()=>{frame=0;viewport()});
 }
 list.addEventListener('scroll',schedule,{passive:true});
 new ResizeObserver(schedule).observe(list);
 container.addEventListener('focusin',e=>{
  if(!e.target.matches('.linePreview'))return;
  const i=+e.target.closest('.line').dataset.id;
  const backwards=e.relatedTarget instanceof Node&&!!(e.relatedTarget.compareDocumentPosition(e.target)&Node.DOCUMENT_POSITION_PRECEDING);
  const el=ensure(i);
  const buttons=el.querySelectorAll('button:enabled,input:enabled:not([hidden])');
  buttons[backwards?buttons.length-1:0]?.focus({preventScroll:true});
 });
 function reset(){
  cancelAnimationFrame(frame);frame=0;mounted.clear();order=[];entries=[];recording=null;query='';
 }
 function update(i){
  const entry=entries[i],l=lines[i];
  if(!entry)return;
  const el=entry.el;
  if(i!==editing&&el.classList.contains('editing')){
   el.querySelector('.editor')?.remove();el.classList.remove('editing');
  }
  if(l.p!==entry.p){
   el.classList.replace('p'+(entry.p%6),'p'+(l.p%6));entry.p=l.p;
  }
  const head=mounted.has(i)?rich(i):preview(i,entry.height);
  if(entry.head!==head){
   el.firstElementChild.outerHTML=head;entry.head=head;
  }
  if(entry.text!==l.t||query!==q){
   el.querySelector('.bodytext').innerHTML=high(l.t);entry.text=l.t;
  }
 }
 function draw(next,empty,mark){
  const same=recording===doc.id;
  const stable=same&&next.length&&order.length===next.length&&next.every((i,k)=>i===order[k]&&entries[i].uid===lines[i].uid);
  const active=document.activeElement;
  const previousEditor=same&&active.matches('#lines textarea')&&entries[+active.closest('.line').dataset.id]?.uid===lines[editing]?.uid;
  if(stable){
   for(const i of order)update(i);
  }else{
   reset();order=next;recording=doc.id;
   container.innerHTML=next.map((i,k)=>{
    const l=lines[i],full=next.length<=smallList||k<16||i===editing||i===current;
    const head=full?rich(i):preview(i);
    if(full)mounted.add(i);
    entries[i]={uid:l.uid,p:l.p,text:l.t,head};
    return '<article class="line p'+(l.p%6)+'" data-id="'+i+'" id="r'+i+'">'+head+
     '<div class="bodytext" title="点击从这里连续播放">'+high(l.t)+'</div></article>';
   }).join('')||empty;
   const nodes=container.children;
   for(let k=0;k<order.length;k++)entries[order[k]].el=nodes[k];
  }
  query=q;
  if(entries[editing]){
   const el=ensure(editing);
   if(!el.querySelector('.editor'))showEditor(editing,false);
   const field=el.querySelector('textarea'),value=(drafts[editing]?.t??lines[editing].t).replace(/\r\n?/g,'\n');
   if(field.value!==value)field.value=value;
   if(previousEditor&&active!==field){
    field.focus({preventScroll:true});
    field.setSelectionRange(active.selectionStart,active.selectionEnd,active.selectionDirection);
    field.scrollTop=active.scrollTop;
   }
  }
  restore(mark);viewport();
 }
 return {draw,ensure,update,bookmark,restore,reset};
}
