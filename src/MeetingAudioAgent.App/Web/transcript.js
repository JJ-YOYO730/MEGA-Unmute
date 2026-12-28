'use strict';
const $=s=>document.querySelector(s), $$=s=>Array.from(document.querySelectorAll(s));
const escape=s=>String(s).replace(/[&<>"']/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
const two=n=>String(n).padStart(2,'0');
function time(sec){
 const n=Math.max(0,Math.floor(sec||0)),h=Math.floor(n/3600);
 return (h?h+':':'')+two(Math.floor(n/60)%60)+':'+two(n%60);
}
function icon(k){
 const paths={
 locked:'M7 10V7a5 5 0 0 1 10 0v3M6 10h12q2 0 2 2v7q0 2-2 2H6q-2 0-2-2v-7q0-2 2-2M12 14v3',
 add:'M5 12h14M12 5v14',undo:'M9 4 3 10l6 6M4 10h9a7 7 0 0 1 7 7v2',
 batch:'M3 6l1.8 1.8L8 4.5M11 6h10M3 13l1.8 1.8L8 11.5M11 13h10M3 20l1.8 1.8L8 18M11 20h10',
 sample:'M3 10v4m4-8v12m5-15v18m5-15v12m4-8v4',
 calendar:'M5 5h14a2 2 0 0 1 2 2v12a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V7a2 2 0 0 1 2-2M7 3v4m10-4v4M3 10h18',
 clock:'M21 12a9 9 0 1 1-18 0 9 9 0 1 1 18 0M12 6v6l4 2',
 users:'M3 20v-1a5 5 0 0 1 5-5h3a5 5 0 0 1 5 5v1M13 7.5a3.5 3.5 0 1 1-7 0 3.5 3.5 0 1 1 7 0M16 4.3a3.5 3.5 0 0 1 0 6.5M18 14.5c2 1 3 2 3 5',
 keyboard:'M4 5h16q2 0 2 2v10q0 2-2 2H4q-2 0-2-2V7q0-2 2-2M6 9h.1M10 9h.1M14 9h.1M18 9h.1M6 12h.1M10 12h.1M14 12h.1M18 12h.1M8 15h8',
 download:'M12 3v12m-5-5 5 5 5-5M4 15v4a1 1 0 0 0 1 1h14a1 1 0 0 0 1-1v-4',
 dots:'M5 12h.1M12 12h.1M19 12h.1',
 search:'M17 10.5a6.8 6.8 0 1 1-13.6 0 6.8 6.8 0 1 1 13.6 0M15.5 15.5l5.2 5.2',
 star:'m12 2.8 2.9 5.9 6.5.94-4.7 4.58 1.1 6.5-5.8-3.06-5.8 3.06 1.1-6.5-4.7-4.58 6.5-.94Z',
 x:'M6 6l12 12M6 18 18 6',check:'M4 12l5 5L20 6',
 play:'M7 4.8Q7 3 8.7 4l12 7q1.6 1 0 2l-12 7Q7 21 7 19.2Z',
 pause:'M6.2 4.5h3V20h-3zM15 4.5h3V20h-3z',
 prev:'M5 5v14M19 5 8 12l11 7Z',next:'M19 5v14M5 5l11 7-11 7Z',
 locate:'M20 12a8 8 0 1 1-16 0 8 8 0 0 1 16 0M12 2v4m10 6h-4m-6 10v-4m-10-6h4m8.5 0a2.5 2.5 0 1 1-5 0 2.5 2.5 0 0 1 5 0',
 chev:'M6 9l6 6 6-6',volume:'M3 9v6h4l5 4V5L7 9ZM16 8q4 4 0 8M19 5q6.3 7 0 14',
 muted:'M3 9v6h4l5 4V5L7 9ZM16 9l6 6m0-6-6 6',queue:'M4 6h16M4 12h8M4 18h8m4-7 5 3.5-5 3.5Z',
 edit:'m15 5 4 4M4 20l4.5-.9L20.3 7.3q1-1 0-2L18.7 3.7q-1-1-2 0L4.9 15.5ZM13 20h7',
 headphones:'M3 15v-3a9 9 0 1 1 18 0v3M3 14q0-1 1-1h3v7H5q-2 0-2-2zM21 14q0-1-1-1h-3v7h2q2 0 2-2z',
 copy:'M10 8h9q2 0 2 2v9q0 2-2 2h-9q-2 0-2-2v-9q0-2 2-2M15 5q0-2-2-2H5q-2 0-2 2v8q0 2 2 2',
 loop:'M3 11V9a4 4 0 0 1 4-4h13l-3-3m0 6 3-3M21 13v2a4 4 0 0 1-4 4H4l3-3m0 6-3-3',
 text:'M4 5h16M4 11h16M4 17h10',audio:'M4 10v4m4-8v12m4-15v18m4-14v10m4-7v4',
 undo10:'M4 5v5h5M4.3 10A8.8 8.8 0 1 1 4 16',redo10:'M20 5v5h-5m4.7 0A8.8 8.8 0 1 0 20 16'
 };
 return '<svg class="ico" viewBox="0 0 24 24" fill="'+(['play','pause','next','prev'].includes(k)?'currentColor':'none')+'" stroke="currentColor" stroke-width="'+(k==='dots'?3.1:1.75)+'" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="'+paths[k]+'"/>'+(k.endsWith('10')?'<text x="12" y="16.4" font-family="Segoe UI,Arial" font-weight="600" font-size="9.6" fill="currentColor" stroke="none" text-anchor="middle">10</text>':'')+'</svg>';
}
$('.leftCtl').append($('#back'));
$$('[data-icon]').forEach(e=>e.outerHTML=icon(e.dataset.icon));
const list=$('#list'),seek=$('#seek'),speeds=[.5,.75,1,1.25,1.5,1.75,2,2.5,3];
const storageKey='unmute.review.1.';
function read(key){try{return JSON.parse(localStorage.getItem(storageKey+key))||{}}catch{return {}}}
const saved=read('preferences');
let stars=new Set(),selected=new Set(), filterView=true, filterListen=true, starred=false, q='',following=true,manual=false, editing=-1,drafts={}, current=-1, mode='auto',results=[],temp=null,showWall=saved.wall??true, fontSize=saved.font||16;
let ended=false, held=null, lastSaved=0, speed=saved.speed||1, vol=saved.volume??.78,baseVol=vol||.78,toastTimer,lastMenu=null,firstSearchPos=null;
let latestRevision=0,visit=0;
let doc=null,lines=[],names=[],all=[],timed=[],total=0,people=[],peaks=[],participant=null;
let pos=0,run=0,live=false,started=false,opening=false,hearing=null,writing=false;
const playing=()=>live;
function persist(){
 if(!doc)return;
 try{
   localStorage.setItem(storageKey+'preferences',JSON.stringify({speed,volume:vol,font:fontSize,wall:showWall}));
   localStorage.setItem(storageKey+doc.id,JSON.stringify({pos:ended?0:temp?.pos??pos,stars:[...stars].map(i=>lines[i].uid)}));
 }catch{}
 lastSaved=Date.now();
}
async function request(method,args={}){
 const {id,revision}=doc;
 const entry=visit;
 let answer;
 try{answer=await bridge.call(method,{...args,recordingId:id,revision})}
 finally{if(entry!==visit)throw new DOMException('页面已切换','AbortError')}
 if(doc?.id!==id||doc.revision!==revision&&method==='samples')throw new Error('转写已更新，请核对当前内容。');
 return answer;
}
async function reloadDoc(){
 const data=await request('reload');
 if(data)receiveDocument(data);
}
const report=e=>{if(e.name!=='AbortError')toast(e.message||String(e))};
const row=i=>document.getElementById('r'+i);
function at(t){
 let a=0,b=timed.length;
 while(a<b){let m=(a+b)>>1;if(lines[timed[m]].a<=t+.0001)a=m+1;else b=m}
 return timed[Math.max(0,a-1)]??-1;
}
const allowed=i=>(!participant||participant.has(lines[i].uid))&&(!selected.size||selected.has(lines[i].p));
const showing=i=>(!filterView||allowed(i))&&(!starred||stars.has(i))&&(!q||lines[i].t.toLowerCase().includes(q));
const ids=()=>all.filter(showing);
const matchedQueue=()=>timed.filter(i=>showing(i)&&(!filterListen||allowed(i)));
function queue(){return mode==='results'?results:filterListen?timed.filter(allowed):timed}
const restricted=()=>mode==='results'||filterListen&&(!!selected.size||!!participant);
const labelP=()=>[...selected].map(p=>names[p]).join('、')||doc.participant?.label||'所选发言';
function toast(t){clearTimeout(toastTimer);$('#toast').textContent=t;$('#toast').hidden=false;toastTimer=setTimeout(()=>$('#toast').hidden=true,4400)}
function high(s){
 if(!q)return escape(s);let n=0,k=0,out='';const low=s.toLowerCase();
 while((k=low.indexOf(q,n))!==-1){out+=escape(s.slice(n,k))+'<mark>'+escape(s.slice(k,k+q.length))+'</mark>';n=k+q.length}
 return out+escape(s.slice(n));
}
function btn(cls,label,k,cap=''){return '<button class="'+cls+'" aria-label="'+label+'" title="'+label+'">'+icon(k)+(cap?'<span>'+cap+'</span>':'')+'</button>'}
function candidateActions(l){
 if(doc.readOnly||!l.advisoryId||!l.candidate)return '';
 const hint=escape(l.candidate);
 return '<div class="advisoryChoice"><span>'+hint+'</span>'+
  '<button type="button" data-voice-choice="accept" title="仅确认本句，不学习声纹" aria-label="仅确认本句的'+hint+'">确认本句</button>'+
  '<button type="button" data-voice-choice="reject" title="仅排除本句的候选人" aria-label="仅排除本句的'+hint+'">不是</button></div>';
}
async function resolveCandidate(i,accept){
 const turn=lines[i];
 if(writing||doc.readOnly||!turn?.advisoryId)return;
 writing=true;
 const buttons=row(i).querySelectorAll('[data-voice-choice]');
 buttons.forEach(b=>b.disabled=true);
 try{
  const result=await request('resolveCandidate',{uid:turn.uid,person:turn.advisoryId,accept});
  await reloadDoc();
  toast(!result?.resolved?'候选已变化，请重新核对':accept?'已确认本句，未学习声纹':'已排除本句候选');
 }catch(e){report(e)}finally{writing=false;buttons.forEach(b=>b.disabled=false)}
}
function lineControls(i){
 const l=lines[i],fav=stars.has(i),changed=l.edited;
 const note=l.warning||l.stamp||(l.advisoryId?null:l.candidate);
 return identityHead(i)+
 (l.valid?'<button class="stamp" title="从这里连续播放" aria-label="从 '+time(l.a)+' 连续播放">'+icon('play')+time(l.a)+'</button>':'<small>时间待核对</small>')+
 (showWall&&l.wall?'<span class="wall">'+escape(l.wall)+'</span>':'')+
 '<span class="playing"><i><b></b><b></b><b></b></i><em></em></span>'+(changed?'<span class="revised">已修订</span>':'')+
 (note?'<small class="lineNote" title="'+escape(l.evidence||l.stampTitle||note)+'">'+escape(note)+'</small>':'')+
 '<div class="rowtools">'+btn('context','听前后对话','headphones','听上下文')+btn('fav'+(fav?' active':''),fav?'取消收藏':'收藏本句','star')+(doc.readOnly?'':btn('markSpeaker','标记说话人','users','标记说话人')+btn('edit','编辑本句','edit','编辑文字'))+btn('extra','更多回听操作','dots')+'</div></div>'+
 candidateActions(l)+(drafts[i]&&editing!==i?'<button class="edit textbtn">未保存</button>':'');
}
const speakerPicker=initSpeakerPicker(),transcriptRows=initTranscriptRows();
function renderPeople(){
 const counts=people.map(()=>0);for(const l of lines)counts[l.p]++;
 $('#participantsN').textContent=counts.filter(Boolean).length+' 个发言分组';
 $('#speakerReport').disabled=!doc?.speakerReport;
 identityUI();
 speakerPicker.update(counts);
 $('#stars').setAttribute('aria-pressed',starred);$('#stars').title=starred?'显示全部发言':'只看收藏';
 $('#nStars').textContent=stars.size;
}
function render(keep=true){
 const mark=keep?transcriptRows.bookmark():null;renderPeople();
 const a=temp?.showContext?all.filter(i=>showing(i)||(lines[i].a>=temp.a&&lines[i].a<temp.b)):ids();
 const empty=a.length?'':(!all.length?'<div class="empty">'+escape(doc.error||'暂无可显示的发言')+'<button class="outlined" id="toolsEmpty">打开原文工具</button></div>':'<div class="empty">'+icon(starred?'star':'search')+'<strong>'+(starred?'没有符合条件的收藏':'没有找到相关发言')+'</strong><button class="outlined" id="emptyClear">清除筛选</button></div>');
 $('#sub').hidden=!participant&&!selected.size&&!starred&&!q;
 $('#filterOptions').hidden=!participant&&!selected.size;$('#onlyView').checked=filterView;$('#onlyListen').checked=filterListen;
 $('#resultCount').textContent=(participant?(doc.participant?.label||'所选人物')+' · ':'')+a.length+' 句 · '+time(a.reduce((s,i)=>s+(lines[i].valid?lines[i].b-lines[i].a:0),0));
 $('#playFound').hidden=(!q&&!starred)||!a.length;
 $('#clearSearch').hidden=!$('#search').value;$('.searchbox kbd').hidden=!$('#clearSearch').hidden;
 transcriptRows.draw(a,empty,mark);sync(true,false);markVisibleRows();
}
function showEditor(i,focus=true){
 const el=transcriptRows.ensure(i);if(!el)return;
 const l=lines[i];el.classList.add('editing');
 el.insertAdjacentHTML('beforeend','<div class="editor"><div class="editorTop"><button class="assignInline textbtn">'+icon(l.locked?'locked':'users')+'标记说话人</button><button class="listen textbtn">'+icon('headphones')+'仅听本句</button></div><textarea aria-label="修订本句文字" rows="3" spellcheck="false">'+escape(drafts[i]?.t??l.t)+'</textarea><div class="editorFoot"><button class="restore" title="载入转写原文，保存后生效">还原原文</button><button class="cancel outlined">取消</button><button class="save primary" title="保存本句（Ctrl+S）">保存修改</button></div></div>');
 const field=el.querySelector('textarea');
 field.oninput=()=>{
    if(!field.isConnected||lines[i]?.uid!==l.uid||doc.readOnly)return;
    const original=drafts[i]?.original??lines[i].t;
    drafts[i]={t:field.value,original};
    request('draft',{uid:l.uid,text:field.value,original}).catch(report);
 };
 if(focus){manual=true;field.focus();reveal(i);followUI()}
}
function startEdit(i){
 if(doc.readOnly)return toast('当前为只读模式');
 if(writing||editing===i)return;
 const last=editing;editing=i;
 transcriptRows.update(last);transcriptRows.update(i);
 showEditor(i);markVisibleRows();
}
async function closeEdit(commit){
 const i=editing;if(i<0||writing||!row(i))return;
 const l=lines[i],field=row(i).querySelector('textarea'),text=field.value.trim();
 if(commit&&!text)return toast('请输入发言内容');
 writing=true;field.readOnly=true;
 try{
  await request(commit?'edit':'draft',{uid:l.uid,text:commit&&text!==l.original?text:null,original:drafts[i]?.original??l.t});
  if(lines[i]?.uid!==l.uid)return;
  delete drafts[i];editing=-1;manual=false;
  if(commit){
   try{await reloadDoc();toast('已保存本句')}
   catch(e){
    if(e.name==='AbortError')return;
    if(lines[i]===l){l.t=text;l.edited=text!==l.original;render()}
    toast('已保存本句，刷新失败。请重新打开本场转写。');
   }
  }else render();
 }catch(e){report(e)}finally{writing=false;field.readOnly=false}
}
function reveal(i,force=false){
 const el=transcriptRows.ensure(i);if(!el)return;
 const b=el.getBoundingClientRect(),v=list.getBoundingClientRect();
 if(force||b.top<v.top+4||b.bottom>v.bottom-8){
 const target=Math.max(8,Math.min((v.height-b.height)*.3,100));
 const distant=b.bottom<v.top-v.height||b.top>v.bottom+v.height;
 list.scrollTo({top:list.scrollTop+b.top-v.top-target,behavior:force||distant||matchMedia('(prefers-reduced-motion: reduce)').matches?'instant':'smooth'});
 }
}
function followUI(){
 $('#follow').setAttribute('aria-pressed',String(following&&!manual));

 $('#back').hidden=(!manual&&!!row(current))||(!row(current)&&current<0);
 $('#back').title=row(current)?'回到播放位置 · '+time(lines[Math.max(0,current)].a):'显示当前发言';$('#back').setAttribute('aria-label',$('#back').title);$('#back').innerHTML=icon('locate')+'<span>'+(row(current)?'回到播放位置':'显示当前发言')+'</span>';$('#follow').hidden=!$('#back').hidden;
}
function modeUI(){
 let name=mode==='results'?'结果连播':restricted()?'只听'+labelP():'全部发言';
 if(temp)name={audition:'归属试听',context:'前后对话',single:'仅听本句',loop:'单句循环'}[temp.type];
 $('#mode span').textContent=name;$('#mode').title=name+' · 更改播放方式';
 const notice=$('#notice');
 notice.hidden=!temp&&(mode==='results'?!started:!!row(current)||current<0);
 if(temp){
 $('#notice span').textContent=temp.type==='context'?'正在听前后对话 · 结束后返回 '+time(temp.pos):temp.type==='single'?'只播放这一句':'循环播放当前句';
 if(temp.type==='audition')$('#notice span').textContent=(temp.samples?'声纹样本':'归属试听')+' · '+(temp.index+1)+' / '+temp.queue.length;
 $('#noticeBtn').textContent='返回原位置';
 }else if(mode==='results'){
 $('#notice span').textContent='连播筛选结果 · 第 '+Math.max(1,results.indexOf(current)+1)+' / '+results.length+' 句';
 $('#noticeBtn').textContent='清除结果筛选';
 }else if(!notice.hidden){
 $('#notice span').textContent='当前声音来自'+names[lines[current].p]+'，原文已被筛选隐藏';$('#noticeBtn').textContent='查看原文';
 }
}
function currentState(){
 const run=playing();
 document.body.classList.toggle('live',run);auditionUI();
 $('#play').innerHTML=icon(run?'pause':'play');
 const v=run?'暂停':ended?'重新播放':'播放';
 $('#play').title=v+'（空格）';$('#play').setAttribute('aria-label',v);
 const tag=row(current)?.querySelector('.playing em');
 if(tag)tag.textContent=run?(opening?'准备中…':'播放中'):ended?'已结束':pos>.03?'已暂停':'当前句';
}
function highlighted(t){
 if(hearing&&!temp?.samples)return hearing.i;
 const i=at(t);
 if(temp?.type==='single'||temp?.type==='loop')return temp.i;
 if(!temp&&restricted()){
   const eligible=j=>mode==='results'?results.includes(j):allowed(j);
   if(ended)return queue().at(-1)??i;
   if(i<0||!eligible(i)||lines[i].b<=t){
     return timed.findLast(j=>lines[j].a<=t&&lines[j].b>t&&eligible(j))??i;
   }
 }
 return i;
}
function update(t,force=false,track=true){
 const i=highlighted(t), previous=current;current=i;
 if(i!==previous||force){
 const last=row(previous);
 if(last&&i!==previous){last.classList.remove('current');last.removeAttribute('aria-current')}
 const active=transcriptRows.ensure(i);
 if(active){active.classList.add('current');active.setAttribute('aria-current','true')}
 currentState();modeUI();followUI();
 if(track&&following&&!manual&&editing<0&&!panel)reveal(i);
 }
 $('#position').textContent=time(t);seek.value=t;seek.setAttribute('aria-valuetext',time(t)+(i>=0?'，'+names[lines[i].p]:''));
 paint(t);
}
function sync(force=false,track=true){if(force)prevX=-1;update(held??pos,force,track)}
// Audio stays in the desktop player. A run ID discards late events from another selection.
function audioCommand(op,args={}){
 const sent=run;
 request('audio',{run,op,...args}).catch(e=>{
  if(sent!==run)return;
  opening=live=started=false;currentState();report(e);
 });
}
function begin(t,go,track=true){
 if(!doc||doc.noAudio&&!temp?.samples){opening=live=started=false;currentState();return toast('本场音频已清理')}
 pos=Math.max(0,Math.min(total,t));ended=false;
 let playIds=temp?temp.ids:restricted()?queue():null;
 if(playIds&&!playIds.length){
  if(started)audioCommand('stop');
  opening=live=started=false;sync(true,false);return toast('所选发言没有可播放的时间信息');
 }
 run++;opening=started=live=go;
 if(go){
   audioCommand('start',{ms:Math.round(pos*1000),paused:false,speed,volume:vol,loop:temp?.type==='loop',
    ids:playIds?.map(i=>lines[i].uid),sample:temp?.samples?hearing.i:null});
 }else audioCommandForPrevious(run-1);
 sync(true,track);
}
function audioCommandForPrevious(old){if(old>0)request('audio',{run:old,op:'stop'}).catch(()=>{})}
function move(t,go=playing(),track=true){
 t=Math.max(0,Math.min(total,t));ended=false;
 if(!started||temp)return begin(t,go,track);
 pos=t;audioCommand('seek',{ms:Math.round(t*1000)});
 if(go!==live)audioCommand(go?'resume':'pause');
 live=go;sync(true,track);
}
bridge.on('player',p=>{
 if(p.run!==run||!doc)return;
 if(p.error){opening=live=started=false;if(temp)exitTemp();toast(p.error);sync(true,false);return}
 if(held!==null)return;
 const was=live,preparing=opening;
 opening=!!p.opening;started=p.active;live=started&&!p.paused;
 if(started&&!temp?.samples)pos=p.pos/1000;
 sync(was!==live||preparing!==opening);
 if(Date.now()-lastSaved>2300)persist();
});
bridge.on('completed',p=>{
 if(p.run!==run)return;
 if(hearing&&temp.index+1<temp.queue.length)return auditionNext(temp.index+1);
 if(temp)return exitTemp(true);
 opening=live=started=false;ended=true;pos=restricted()?(lines[queue().at(-1)]?.b??pos):total;sync(true,false);persist();
});
function compatible(t,step=1){
 if(!restricted())return t;
 const a=queue();
 if(!a.length||a.some(i=>lines[i].a<=t&&t<lines[i].b))return t;
 const match=step>0?a.find(i=>lines[i].a>=t):a.findLast(i=>lines[i].a<t);
 return lines[match??(step>0?a.at(-1):a[0])].a;
}
function fromLine(i){
 if(!lines[i]?.valid)return toast('这句缺少可靠时间，请从附近发言开始回听。');
 if(filterListen&&!allowed(i))return toast('已开启只听所选。可听上下文，或取消只听所选后播放其他人。');
 if(mode==='results'&&!results.includes(i))return toast('这句不在当前结果里，请先清除筛选。');
 cancelTemp();
 manual=!following||editing>=0;move(lines[i].a,true);
}
function cancelTemp(){
 if(!temp)return;
 const old=temp;temp=hearing=null;manual=old.manual;
 if(started)audioCommand('stop');
 started=false;
 if(old.showContext)render();
 auditionUI();
}
function exitTemp(natural=false){
 if(!temp)return;
 const old=temp;cancelTemp();
 if(old.type==='single'&&natural)begin(old.a,false,false);
 else begin(old.pos,old.run,false);
 if(old.type==='context'&&!manual&&following)reveal(current,true);
}
function takePlace(){
 const saved=temp||{pos,run:playing(),manual};
 cancelTemp();
 return {pos:saved.pos,run:saved.run,manual:saved.manual};
}
function clip(type,i){
 if(!lines[i]?.valid)return toast('这句缺少可靠时间。');
 const saved=takePlace(),k=timed.indexOf(i);
 const subset=type==='context'?timed.slice(Math.max(k-1,0),k+2):[i];
 temp={...saved,type,i,a:lines[subset[0]].a,b:lines[subset.at(-1)].b,ids:subset,showContext:subset.some(j=>!row(j))};
 if(temp.showContext)render();
 begin(temp.a,true,editing<0);
}
function audition(indices,key){startAudition(indices.filter(i=>lines[i]?.valid),key,false)}
function auditionSamples(samples,key){startAudition(samples,key,true)}
function startAudition(a,key,samples){
 if(!a.length)return toast('无可试听的片段');
 temp={...takePlace(),type:'audition',queue:a,key,samples};
 auditionNext(0);
}
function auditionNext(index){
 const i=temp.queue[index];hearing={key:temp.key,i};temp.index=index;
 temp.ids=temp.samples?null:[i];
 temp.a=temp.samples?temp.pos:lines[i].a;
 temp.b=temp.samples?temp.pos:lines[i].b;
 begin(temp.a,true,false);
}
function endAudition(){if(hearing)exitTemp()}
function togglePlay(){
 if(!doc)return;
 if(started){audioCommand(live?'pause':'resume');live=!live;currentState();persist();return}
 if(mode==='results'&&!results.includes(current))return playResults();
 begin(compatible(ended||pos>=total-.03?0:pos),true);
}
function skip(n){
 if(hearing){const k=temp.index+n;if(k>=0&&k<temp.queue.length)auditionNext(k);return}
 cancelTemp();const a=queue();
 const target=n>0?a.find(j=>j>current):a.findLast(j=>j<current);
 if(target===undefined)return toast(n>0?'已是最后一句':'已是第一句');
 if(editing<0)manual=!following;
 move(lines[target].a,playing());reveal(target,true);
}
function jog(s){
 cancelTemp();
 move(compatible(Math.min(total,Math.max(0,pos+s)),s),playing());
}
function settings(){if(started)audioCommand('settings',{speed,volume:vol})}
function setSpeed(s){speed=s;settings();$('#speed').textContent=(Number.isInteger(s)?s.toFixed(1):s)+'×'}
function setVolume(v){
 vol=Number(v);if(vol>0)baseVol=vol;
 settings();$('#volume').value=vol;
 $('#mute').innerHTML=icon(!vol?'muted':'volume');$('#mute').title=!vol?'取消静音':'静音';
 $('#mute').setAttribute('aria-label',$('#mute').title);
}
function onFilter(keep=false,adjust=true){
 const reset=!!temp||mode==='results';
 if(temp){pos=temp.pos;live=temp.run;cancelTemp()}
 mode=q||starred?'results':'auto';
 results=mode==='results'?matchedQueue():[];
 ended=false;
 // Typing must not repeatedly start playback or fall back to the full meeting.
 if(mode==='results'||reset&&!adjust){
   if(started||live)begin(pos,false,false);
   render(keep);
   return;
 }
 render(keep);
 if(adjust||reset){
   let t=compatible(pos);
   if(restricted()&&!queue().some(i=>lines[i].b>pos))t=lines[queue()[0]]?.a??pos;
   if(started||live)begin(t,live,false);
   else{pos=t;sync(true,false)}
 }
 if(!keep&&row(current)&&!q&&!starred)reveal(current,true);
}
function unfilter(){
 if(participant){participant=null;request('unfilter').catch(report)}
}
function clearAll(){
 unfilter();selected.clear();starred=false;filterView=filterListen=true;$('#search').value=q='';onFilter();
}
function showPlaying(){
 if(!row(current)){
 q='';starred=false;$('#search').value='';filterView=false;onFilter(false,false);
 }
 manual=false;following=true;followUI();reveal(current,true);
}
function playResults(){
 const matches=matchedQueue();if(!matches.length)return toast('结果中没有可播放的发言');
 cancelTemp();mode='results';results=matches;manual=false;following=true;
 begin(lines[results[0]].a,true);reveal(results[0],true);
}
$('#play').onclick=togglePlay;
$('#prev').onclick=()=>skip(-1);$('#next').onclick=()=>skip(1);
$('#rewind').onclick=()=>jog(-10);$('#forward').onclick=()=>jog(10);
$('#follow').onclick=()=>{if(!following||manual)showPlaying();else{following=false;followUI();toast('已关闭自动跟随')}};
$('#back').onclick=showPlaying;
$('#mute').onclick=()=>{setVolume(vol?0:baseVol);persist()};
$('#volume').oninput=e=>{setVolume(e.target.value);persist()};
$('#onlyView').onchange=e=>{filterView=e.target.checked;onFilter(false,false)};
$('#onlyListen').onchange=e=>{filterListen=e.target.checked;onFilter(true)};
$('#stars').onclick=()=>{starred=!starred;onFilter(false,false)};
$('#clear').onclick=clearAll;
$('#search').oninput=e=>{
 if(!q)firstSearchPos=transcriptRows.bookmark();
 q=e.target.value.trim().toLowerCase();onFilter(false,false);
 if(!q&&firstSearchPos!==null){transcriptRows.restore(firstSearchPos);firstSearchPos=null}
};
$('#clearSearch').onclick=()=>{$('#search').value='';$('#search').dispatchEvent(new Event('input'));$('#search').focus()};
$('#playFound').onclick=playResults;
$('#noticeBtn').onclick=()=>{
 if(temp){exitTemp();return}
 if(mode==='results'){starred=false;$('#search').value=q='';onFilter(true)}
 else showPlaying();
};
function guardScroll(){
 if(!manual&&following&&playing()){manual=true;followUI()}
}
list.addEventListener('wheel',guardScroll,{passive:true});
list.addEventListener('touchmove',guardScroll,{passive:true});
list.addEventListener('pointerdown',e=>{if(e.target===list)guardScroll()});
bridge.on('deactivate',m=>{
 if(m.revision<latestRevision)return;
 visit++;
 if(temp){pos=temp.pos;temp=hearing=null}
 opening=started=live=false;held=null;dragging=false;run++;persist();
});
window.addEventListener('pagehide',persist);
const wave=$('#wave'),canvas=$('#bars'),ctx=canvas.getContext('2d');
let waveBars=[],W=0,H=0,prevX=-1;
function measure(){
 W=wave.clientWidth;H=wave.clientHeight;
 const d=window.devicePixelRatio||1;
 canvas.width=Math.round(W*d);canvas.height=Math.round(H*d);ctx.setTransform(d,0,0,d,0,0);
 waveBars=[];const n=Math.floor(W/3.6);
 for(let k=0;k<n;k++){
 const start=Math.floor(k*peaks.length/n),end=Math.max(start+1,Math.floor((k+1)*peaks.length/n));
 const v=peaks.slice(start,end),amp=v.length?Math.min(1,Math.sqrt(Math.max(...v)/21000)):0;
 waveBars.push({x:(k+.5)*W/n,h:Math.max(2.6,amp*(H-7)),i:at((k+.5)*total/n)});
 }
 prevX=-1;paint(held??pos);
}
function paint(t){
 if(!doc||!total||!W||!H){ctx.clearRect(0,0,W,H);return}
 const x=Math.min(W-1,Math.max(1.5,t/total*W));
 if(Math.abs(x-prevX)<.24)return;
 prevX=x;ctx.clearRect(0,0,W,H);ctx.lineCap='round';ctx.lineWidth=2.25;
 const shown=temp?.ids|| (restricted()?queue():null);
 const selectedBars=shown?new Set(shown):null;
 for(const b of waveBars){
 const on=!selectedBars||selectedBars.has(b.i);
 ctx.strokeStyle=!on?'#e3e8ef':b.x<x?'#2678ee':(restricted()||temp?'#78aaf2':'#aac6ed');
 const h=on?b.h:b.h*.6;ctx.beginPath();ctx.moveTo(b.x,(H-h)/2);ctx.lineTo(b.x,(H+h)/2);ctx.stroke();
 }
 ctx.lineWidth=2.4;ctx.strokeStyle='#176ae8';ctx.beginPath();ctx.moveTo(x,4);ctx.lineTo(x,H-4);ctx.stroke();
 ctx.fillStyle='#176ae8';ctx.beginPath();ctx.arc(Math.min(W-4,Math.max(4,x)),4.5,4,0,Math.PI*2);ctx.fill();
}
function previewAt(t){
 const tip=$('#tip'),l=lines[at(t)];tip.hidden=false;
 tip.innerHTML='<b>'+time(t)+(l?'  ·  '+escape(names[l.p]):'')+'</b>'+(l?escape(l.t):'')+(restricted()&&compatible(t)!==t?'<br>松开后跳到 '+time(compatible(t)):'');
 tip.style.left=Math.min(Math.max(t/total*W-tip.offsetWidth/2,0),W-tip.offsetWidth)+'px';
}
new ResizeObserver(measure).observe(wave);
let dragging=false,wasRunning=false;
seek.onpointerdown=()=>{dragging=true;wasRunning=playing();held=pos;if(wasRunning)audioCommand('pause')};
seek.oninput=()=>{held=+seek.value;cancelTemp();update(held,false,false);previewAt(held)};
function commitSeek(){
 if(held===null)return;
 const run=dragging?wasRunning:playing(),resumeAfterDrag=dragging&&wasRunning,t=held;held=null;dragging=false;cancelTemp();
 if(editing<0)manual=!following;
 if(started&&resumeAfterDrag)live=false;move(compatible(t),run);persist();$('#tip').hidden=true;
 if(editing<0&&following)reveal(current,true);
}
seek.onchange=commitSeek;seek.onpointerup=()=>setTimeout(commitSeek,0);seek.onpointercancel=commitSeek;
seek.onpointermove=e=>{const r=seek.getBoundingClientRect();previewAt(Math.max(0,Math.min(1,(e.clientX-r.left)/r.width))*total)};
seek.onpointerleave=()=>{if(!dragging)$('#tip').hidden=true};
let menuY=0;
function closeMenu(){
 speakerPicker.close();
 const p=$('#pop'), book=$('#sampleBook');
 if(p.contains(book))$('#secondaryActions').append(book);
 p.hidden=true;p.replaceChildren();lastMenu=null;
}
$('#sampleBook').addEventListener('click',closeMenu);
function menu(anchor,items,label=''){
 if(lastMenu===anchor){closeMenu();return}
 closeMenu();lastMenu=anchor;menuY=list.scrollTop;
 const p=$('#pop');p.hidden=false;
 p.innerHTML=(label?'<small>'+escape(label)+'</small>':'')+items.map((it,i)=>{
 if(!it)return '<hr>';
 if(it instanceof HTMLElement)return '<span data-book></span>';
 const [name,fn,k,sel,value]=it;
 return '<button data-act="'+i+'" '+(value?'data-speed="'+value+'"':'')+' class="'+(sel?'sel':'')+'">'+(k?icon(k):'')+escape(name)+(sel?'<span class="check">'+icon('check')+'</span>':'')+'</button>';
 }).join('');
 p.querySelector('[data-book]')?.replaceWith($('#sampleBook'));
 const a=anchor.getBoundingClientRect();p.style.left=Math.max(8,Math.min(innerWidth-p.offsetWidth-8,a.right-p.offsetWidth))+'px';
 const below=a.bottom+p.offsetHeight+12<innerHeight;
 p.style.top=Math.max(8,below?a.bottom+6:Math.min(innerHeight-8-p.offsetHeight,a.top-p.offsetHeight-6))+'px';
 p.onclick=e=>{const t=e.target.closest('[data-act]');if(!t)return;const fn=items[+t.dataset.act][1];closeMenu();fn()};
}
document.addEventListener('pointerdown',e=>{if(lastMenu&&!$('#pop').contains(e.target)&&!lastMenu.contains(e.target))closeMenu()});
window.addEventListener('resize',closeMenu);list.addEventListener('scroll',()=>{if(lastMenu&&list.contains(lastMenu)&&Math.abs(list.scrollTop-menuY)>6)closeMenu()});
function copyLine(i){request('copy',{uid:lines[i].uid}).then(()=>toast('已复制带时间的原话')).catch(report)}
function exportText(a){request('export',{ids:a.map(i=>lines[i].uid)}).catch(report)}
function advanced(i=current){request('advanced',{uid:lines[i]?.uid}).catch(report)}
function extra(el,i){menu(el,[
 ['从这里连播',()=>fromLine(i),'play'],
 ['仅听本句',()=>clip('single',i),'headphones'],
 ['单句循环',()=>clip('loop',i),'loop'],
 ['听前后对话',()=>clip('context',i),'queue'],
 null,['只听'+names[lines[i].p],()=>{selected=new Set([lines[i].p]);filterView=false;filterListen=true;onFilter(true);fromLine(i)},'audio'],
 ['复制带时间的原话',()=>copyLine(i),'copy'],
 ['编辑本句',()=>startEdit(i),'edit'],['更多原文工具',()=>advanced(i),'dots']
])}
list.onclick=e=>{
 const b=e.target.closest('button');if(!b)return;
 if(b.id==='emptyClear'){clearAll();return}
 if(b.id==='toolsEmpty'){advanced();return}
 const i=+b.closest('.line').dataset.id;
 if(b.dataset.voiceChoice){void resolveCandidate(i,b.dataset.voiceChoice==='accept');return}
 if(b.matches('.avatar,.person,.assignInline,.idBadge,.markSpeaker')){openAssign(i);return}
 if(b.matches('.stamp,.linePreview'))fromLine(i);
 else if(b.matches('.context'))clip('context',i);
 else if(b.matches('.listen'))clip('single',i);
 else if(b.matches('.extra'))extra(b,i);
 else if(b.matches('.fav')){
 const was=stars.has(i);if(was)stars.delete(i);else stars.add(i);
 if(starred)onFilter(true,false);
 else{b.classList.toggle('active',!was);b.title=was?'收藏本句':'取消收藏';b.setAttribute('aria-label',b.title);renderPeople()}
 persist();toast(was?'已取消收藏':'已加入收藏');
 }
 else if(b.matches('.edit'))startEdit(i);
 else if(b.matches('.cancel'))closeEdit(false);
 else if(b.matches('.save'))closeEdit(true);
 else if(b.matches('.restore')){const field=row(i).querySelector('textarea');field.value=lines[i].original;field.dispatchEvent(new Event('input'));field.focus()}
};
list.addEventListener('click',e=>{
 const t=e.target.closest('.bodytext');
 if(t&&e.detail<2&&getSelection()?.isCollapsed!==false)fromLine(+t.closest('.line').dataset.id);
});
$('#speed').onclick=e=>menu(e.currentTarget,speeds.map(n=>[(Number.isInteger(n)?n.toFixed(1):n)+'×',()=>{setSpeed(n);persist()},'',speed===n,n]),'播放速度');
$('#mode').onclick=e=>{
 let opts=[['全部发言',()=>{starred=false;$('#search').value=q='';filterListen=false;onFilter(true)},'queue',!temp&&!restricted()]];
 if(selected.size||participant)opts.push(['只听'+labelP(),()=>{starred=false;$('#search').value=q='';filterListen=true;onFilter(true)},'audio',!temp&&restricted()&&mode!=='results']);
 if(ids().length&&(starred||q))opts.push(['连播当前结果',playResults,'play',mode==='results']);
 opts.push(null,['单句循环',()=>clip('loop',current),'loop',temp?.type==='loop'],['听前后对话',()=>clip('context',current),'headphones',temp?.type==='context']);
 if(temp)opts.push(['返回原位置',()=>exitTemp(),'locate']);
 menu(e.currentTarget,opts,'播放方式');
};
$('#export').onclick=e=>{
 let opts=[['全部原文',()=>exportText(all,'全部原文'),'text']];
 if(ids().length&&ids().length!==lines.length)opts.push(['当前筛选结果',()=>exportText(ids(),'筛选结果'),'queue']);
 if(stars.size)opts.push(['收藏的原话',()=>exportText(all.filter(i=>stars.has(i)),'收藏'),'star']);
 menu(e.currentTarget,opts,'导出为 TXT');
};
function dialog(title,html){
 const d=$('#dialog');d.innerHTML='<div class="dialoghead"><h2>'+title+'</h2><button aria-label="关闭" class="square">'+icon('x')+'</button></div>'+html;
 d.querySelector('button').onclick=()=>d.close();d.showModal();
}
function showSpeakerReport(){
 const reportData=doc?.speakerReport;
 if(!reportData)return;
 const d=$('#dialog');
 const selectedKey=d.querySelector(':focus')?.dataset.reportKey;
 const groups=reportData.groups.map(group=>'<button class="reportGroup" data-report-key="'+escape(group.key)+'"><span>'+
   escape(group.label)+'</span><b>'+group.count+' 句</b>'+icon('next')+'</button>').join('');
 const html='<div id="speakerReportBody"><p>'+escape(reportData.evidence)+'</p>'+
   (reportData.detail?'<p>'+escape(reportData.detail)+'</p>':'')+
   (groups?'<div class="reportGroups" aria-label="按识别状态筛选本场发言">'+groups+'</div>'+
     '<p>按本场可见原文统计，共 '+lines.length+' 句。点击分类可筛选并试听。候选须经确认才会归属到人物。</p>':
     '<p>当前没有可核对的发言。</p>')+
   (doc.canRevokePage?'<button id="pageSettings" class="textbtn">打开原文工具，管理页面标注</button>':'')+'</div>';
 if(d.open&&$('#speakerReportBody'))$('#speakerReportBody').outerHTML=html;
 else dialog('发言人识别情况',html);
 if($('#pageSettings'))$('#pageSettings').onclick=()=>{d.close();advanced()};
 for(const b of $$('#speakerReportBody [data-report-key]')){
  if(b.dataset.reportKey===selectedKey)b.focus();
  b.onclick=()=>{d.close();request('speakerFilter',{key:b.dataset.reportKey}).catch(report)};
 }
}
$('#speakerReport').onclick=showSpeakerReport;
function help(){
 dialog('快捷键与操作',[
 ['播放或暂停','空格'],['后退或前进 10 秒','←  →'],['上一句或下一句','↑  ↓'],['搜索本场原文','Ctrl + F'],['标记说话人','点句旁的标记说话人或姓名'],['批量选择','点击批量标记'],['保存当前修订','Ctrl + S'],['从这里连续播放','点时间或正文'],['仅听本句、循环或复制原话','句末 ···'],['操作说明','?']
 ].map(([a,b])=>'<div class="keyrow">'+a+'<kbd>'+b+'</kbd></div>').join('')+
 '<p>在顶部下拉框搜索说话人，单选立即生效，多选后点应用。只看所选控制原文范围，只听所选按原时间跳过其他人。滚动查阅时暂停跟随，点「回到播放位置」继续。</p><p>标记说话人时可选本句、同组或手动多选。声纹学习默认关闭，已学习样本可在更多菜单中管理。更多菜单里可打开原文工具，处理移除与恢复、重新识别、重新转写和多格式导出。</p>');
}
$('#keys').onclick=help;
$('#more').onclick=e=>menu(e.currentTarget,[
 ...(Object.keys(drafts).length?[['查看未保存的修订',()=>{
  const i=Number(Object.keys(drafts)[0]);
  if(!row(i)){starred=filterView=false;$('#search').value=q='';onFilter(true,false)}
  if(editing!==i)startEdit(i);
  reveal(i,true);
 },'edit'],null]:[]),
 ...[15,16,18,20].map((n,i)=>[['小号文字','标准文字','大号文字','特大文字'][i],()=>{fontSize=n;document.documentElement.style.setProperty('--font',n+'px');persist()},'text',fontSize===n]),
 null,['显示实际时间',()=>{showWall=!showWall;render();persist()},'clock',showWall],
 null,$('#sampleBook'),['快捷键与操作',help,'keyboard'],['刷新原文',()=>reloadDoc().catch(report),'undo'],null,
 ['原文工具 · 重新识别与转写等',()=>advanced(),'dots']
 ],'更多操作');
document.addEventListener('keydown',e=>{
 if(!doc||$('#dialog').open||e.isComposing)return;
 const tag=e.target.tagName;
 if(e.key==='Escape'){
 if(lastMenu){closeMenu();return}
 if(e.target.id==='search'){$('#clearSearch').click();e.target.blur();return}
 if(temp)exitTemp();else if(panel)closeIdentity();return;
 }
 if((e.ctrlKey||e.metaKey)&&e.key.toLowerCase()==='f'){e.preventDefault();$('#search').focus();$('#search').select();return}
 if((e.ctrlKey||e.metaKey)&&e.key.toLowerCase()==='s'&&editing>=0&&row(editing)){e.preventDefault();closeEdit(true);return}
 if(e.target.id==='search'&&e.key==='Enter'){e.preventDefault();playResults();return}
 if(e.target.type==='range'&&e.code==='Space'){e.preventDefault();if(!e.repeat)togglePlay();return}
 if(e.target.closest('#identity')||e.target.tagName==='BUTTON'&&e.code==='Space'&&e.target.matches(':focus-visible'))return;
 if(['INPUT','TEXTAREA','SELECT'].includes(tag)||e.ctrlKey||e.altKey||e.metaKey)return;
 const actions={Space:togglePlay,ArrowLeft:()=>jog(-10),ArrowRight:()=>jog(10),ArrowUp:()=>skip(-1),ArrowDown:()=>skip(1)};
 if(actions[e.code]){e.preventDefault();if(!e.repeat||e.code!=='Space')actions[e.code]()}
 if(e.key==='?')help();
 if(e.key==='PageDown'||e.key==='PageUp')guardScroll();
});
function focusLine(uid){
 const i=lines.findIndex(l=>l.uid===uid);if(i<0)return;
 if(!row(i)){starred=filterView=false;$('#search').value=q='';onFilter(true,false)}
 if(lines[i].valid){
   cancelTemp();
   if(q||starred){mode='results';results=matchedQueue()}
   else mode='auto';
   begin(lines[i].a,false,false);
 }
 reveal(i,true);
}
function receiveDocument(data){
 // Host revisions span every recording in this WebView. A delayed response
 // from A must not replace B, even when A is opened again later.
 if(data.revision<=latestRevision)return;
 latestRevision=data.revision;
 const same=doc?.id===data.id;
 const entering=!!data.entering;
 const keepAssignment=same&&!entering&&retainAssignment(data);
 const reopenBook=same&&!entering&&panel?.kind==='book'?{filter:panel.filter,page:panel.page}:null;
 if(entering){
  visit++;
  if(temp)pos=temp.pos;
  temp=hearing=null;opening=started=live=false;held=null;dragging=false;run++;
  closeIdentity();$('#dialog').close();$('#tip').hidden=true;
  clearTimeout(toastTimer);$('#toast').hidden=true;$('#toast').textContent='';
 }
 const newParticipant=data.participant&&(!participant||data.participant.ids.length!==participant.size||data.participant.ids.some(k=>!participant.has(k)));
 const chosen=same&&!newParticipant?new Set(lines.filter(l=>selected.has(l.p)).map(l=>l.filterKey)):new Set();
 // Follow a renamed group only when its full membership is unchanged.
 if(chosen.size){
   const keys=new Set(data.lines.map(l=>l.filterKey));
   for(const key of [...chosen]){
    if(keys.has(key))continue;
    const old=lines.filter(l=>l.filterKey===key);
    if(!old.length)continue;
    const previous=new Set(old.map(l=>l.uid));
    const replacement=data.lines.find(l=>previous.has(l.uid));
    if(!replacement)continue;
    const next=data.lines.filter(l=>l.filterKey===replacement.filterKey);
    if(next.length===previous.size&&next.every(l=>previous.has(l.uid))){
     chosen.delete(key);chosen.add(replacement.filterKey);
    }
   }
 }
 const wasResults=same&&!newParticipant&&!!(q||starred);
 if(newParticipant){starred=false;filterListen=filterView=true;$('#search').value=q=''}
 const open=same&&!data.readOnly?lines[editing]?.uid:null;
 // The host snapshot can predate the last input event. Do not replace the
 // active draft or its original conflict base with an older echo.
 const activeDraft=open&&!entering?drafts[editing]:null;
 const restart=same&&!entering&&(restricted()||!!temp);
 const previousQueue=restart&&!temp&&started?queue().map(i=>lines[i]):null;
 const retired=data.noAudio&&!doc?.noAudio;
 if(doc)persist();
 if(temp){pos=temp.pos;live=temp.run;temp=hearing=null}
 if(!same){
  pos=0;opening=live=started=ended=false;run++;held=null;dragging=false;
  peaks=[];starred=false;manual=false;following=true;
  filterListen=filterView=true;$('#search').value=q='';list.scrollTop=0;firstSearchPos=null;
 }
 // The fixed “More” menu targets the current document. A refresh after a person or
 // sample edit may arrive between two clicks. Keep it only if its actions still apply.
 if(!same||entering||lastMenu!==$('#more')||doc.readOnly!==data.readOnly||
    !!Object.keys(drafts).length!==data.lines.some(l=>l.draft!=null))closeMenu();
 doc=data;lines=doc.lines.map((l,id)=>({...l,id}));
 if(keepAssignment)panel.source=lines;
 names=doc.names;people=names.map((_,p)=>p);all=lines.map(l=>l.id);
 timed=all.filter(i=>lines[i].valid).sort((a,b)=>lines[a].a-lines[b].a);
 total=doc.durationMs/1000;
 const memory=read(doc.id),fav=new Set(memory.stars||[]);
 if(!same)pos=Math.max(0,Math.min(total,memory.pos||0));
 stars=new Set(all.filter(i=>fav.has(lines[i].uid)));
 participant=doc.participant?new Set(doc.participant.ids):null;
 selected=new Set(lines.filter(l=>chosen.has(l.filterKey)).map(l=>l.p));
 const lostSpeaker=chosen.size>selected.size;
 drafts={};for(const l of lines)if(l.draft!=null)drafts[l.id]={t:l.draft,original:l.draftBase};
 editing=lines.findIndex(l=>l.uid===open);
 if(editing<0&&!same&&!doc.readOnly)editing=lines.findIndex(l=>l.draft!=null);
 if(editing>=0&&activeDraft){
  if(activeDraft.t===lines[editing].t)delete drafts[editing];
  else drafts[editing]=activeDraft;
 }
 results=wasResults?matchedQueue():[];
 mode=wasResults?'results':'auto';
 if(lostSpeaker||wasResults&&!results.length){
   live=false;toast(lostSpeaker?'筛选的人物有变化，已暂停播放，请重新选择。':'当前没有可连播的结果。');
 }
 $('h1').textContent=$('h1').title=doc.title;
 $('#clock').textContent=doc.start||'录音时间未知';
 $('#state').textContent=doc.noAudio?'音频已清理':doc.readOnly?'只读':doc.state;
 $('#state').title=doc.error||'';
 $('#len').textContent=$('#duration').textContent=time(total);
 seek.max=total;seek.disabled=!total||doc.noAudio;
 for(const id of ['play','rewind','forward','prev','next'])$('#'+id).disabled=doc.noAudio;
 $('#export').disabled=!all.length;
 setVolume(vol);setSpeed(speed);render(same);measure();
 if($('#dialog').open&&$('#speakerReportBody'))showSpeakerReport();
 if(retired){if(started)audioCommand('stop');opening=live=started=false;sync(true,false)}
 else if(!entering&&(restart||newParticipant||lostSpeaker)){
  const next=queue();
  const unchanged=previousQueue&&started&&previousQueue.length===next.length&&previousQueue.every((l,k)=>{
   const n=lines[next[k]];return l.uid===n.uid&&l.a===n.a&&l.b===n.b;
  });
  if(!unchanged||lostSpeaker||wasResults&&!results.length)begin(compatible(pos),live,false);
 }
 if(reopenBook)openBook(reopenBook.filter,reopenBook.page);
 if(entering&&newParticipant){pos=compatible(pos);sync(true,false)}
 if(!same&&pos>0)reveal(current,true);
 if(entering)bridge.call('rendered',{recordingId:data.id,revision:data.revision}).catch(report);
}
bridge.on('document',receiveDocument);
const isCurrent=m=>m.recordingId===doc?.id&&m.revision===doc?.revision;
bridge.on('playLine',m=>{if(isCurrent(m))clip('single',lines.findIndex(l=>l.uid===m.id))});
bridge.on('focus',m=>{if(isCurrent(m))focusLine(m.id)});
bridge.on('participants',m=>{
 if(!isCurrent(m))return;
 starred=false;$('#search').value=q='';doc.participant=m;participant=new Set(m.ids);selected.clear();filterListen=filterView=true;onFilter();
});
bridge.on('shortcut',m=>{
 if(!isCurrent(m))return;
 if(m.command==='search'){$('#search').focus();$('#search').select()}
 if(m.command==='save')closeEdit(true);
});
bridge.on('wave',m=>{if(m.id===doc?.id){peaks=m.peaks;measure()}});
bridge.on('forget',m=>{
 latestRevision=Math.max(latestRevision,m.revision);
 if(doc?.id===m.id&&m.revision>=doc.revision){
  visit++;
  temp=hearing=null;run++;opening=live=started=false;closeIdentity();closeMenu();
  transcriptRows.reset();firstSearchPos=null;
  doc=null;lines=[];all=[];timed=[];names=[];results=[];drafts={};peaks=[];stars.clear();participant=null;
  total=pos=0;current=editing=-1;$('#search').value='';$('#dialog').close();
  for(const el of $$('h1,#lines,#people,#panelBody,#panelFoot,#toast,#clock,#state,#tip,#notice span,#participantsN,#len'))el.replaceChildren();
  $('#toast').hidden=$('#notice').hidden=$('#tip').hidden=true;measure();
 }
 try{localStorage.removeItem(storageKey+m.id)}catch{}
});
initIdentity();document.documentElement.style.setProperty('--font',fontSize+'px');
bridge.ready();
