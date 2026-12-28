"""Offline WebView fixture. Run with Python + Playwright and a locally installed Edge.

    python scripts/benchmark-transcript.py --baseline 71f73a8 --rows 2000 --runs 3

Uses a private, temporary browser profile, a file-only route and a synthetic
postMessage bridge. Never launch the application, play audio or read user data.
"""
import argparse
import json
import statistics
import subprocess
import tempfile
from pathlib import Path

from playwright.sync_api import sync_playwright

ROOT = Path(__file__).resolve().parents[1]
WEB = Path("src/MeetingAudioAgent.App/Web")
SHIM = r"""
window.outgoing = [];
window.chrome = window.chrome || {};
window.chrome.webview = {
  addEventListener(_, receive) { window.send = (event, data) => receive({data: {event, data}});
    window.answer = (id, result) => receive({data: {id, ok: true, result}}); },
  postMessage({id, method, args}) {
    outgoing.push({method, args});
    if (method === 'rendered') window.readyAt = performance.now();
    if (method === 'resolveCandidate') {
      const line = fixture.lines.find(l => l.uid === args.uid);
      line.manual = args.accept;
      if (!args.accept) line.rejected = [args.person];
      line.candidate = line.advisoryId = null;
    }
    if (method === 'edit' || method === 'draft' && args.text == null) {
      const line = fixture.lines.find(l => l.uid === args.uid);
      if (method === 'edit') { line.t = args.text ?? line.original; line.edited = args.text != null; }
      line.draft = line.draftBase = null;
    }
    if (id) queueMicrotask(() => answer(id, method === 'reload' ? fresh() :
      method === 'resolveCandidate' ? {resolved:true} : true));
  }
};
window.make = (count, id='fixture-A') => {
  const names = ['说话人 1','测试甲','测试乙','测试丙','说话人 5'];
  const people = names.slice(1,4).map((name,i) => ({name, id:'person-'+i}));
  const lines = Array.from({length:count}, (_,i) => {
    const text = '合成进度 ' + i + '，讨论任务分工，核对待办事项。' +
      (i%7===3?'详细的合成内容。'.repeat(16):'') + (i===count-2?'唯一索引 <X> & ":"':'');
    return {uid:id+'-line-'+i, p:i%5, filterKey:'key-'+(i%5), group:'group-'+(i%17),
      t:text, original:text, edited:false, a:i*3, b:i*3+2.5, valid:true, wall:'09:10:30',
      rejected:[], locked:false, manual:false, learn:true, bulk:true, speakerTip:'测试合成证据',
      candidate:i%9===0?'声纹候选 · 测试甲':null, advisoryId:i%9===0?people[0].id:null};
  });
  return {id,revision:0,title:'合成逐字稿',durationMs:count*3000,readOnly:false,
    noAudio:false,state:'已完成',lines,names,people,sampleCount:0,participant:null};
};
window.serial = 0;
window.fresh = (entering=false) => ({...structuredClone(fixture),revision:++serial,entering});
window.host = (event, args={}) => send(event,{recordingId:doc.id, revision:doc.revision, ...args});
window.settle = () => new Promise(done => requestAnimationFrame(()=>requestAnimationFrame(()=>done(true))));
window.change = (node,value,event='input') => {node.value=value;node.dispatchEvent(new Event(event,{bubbles:true}))};
window.measureLayout = fn => {
  const start = performance.now();
  fn();
  void document.querySelector('#list').scrollHeight;
  return +(performance.now()-start).toFixed(1);
};
window.check = (condition,description) => {
  if (!condition) throw new Error(description);
  window.checks.push(description);
};
window.checks = [];
"""


def snapshot(dest, revision=None):
    if revision:
        ref = subprocess.check_output(["git", "rev-parse", "--verify", "--end-of-options",
                                       revision+"^{commit}"], cwd=ROOT, text=True).strip()
        files = subprocess.check_output(["git", "ls-tree", "-r", "--name-only", ref,
                                         "--", WEB.as_posix()], cwd=ROOT, text=True).splitlines()
    else:
        files = [(WEB/f.name).as_posix() for f in (ROOT/WEB).iterdir()]
    dest.mkdir()
    for name in files:
        path = Path(name)
        if (path.name == 'bridge.js' or path.name.startswith('transcript')) and path.suffix in ('.html', '.css', '.js'):
            contents = subprocess.check_output(["git", "show", f"{ref}:{name}"], cwd=ROOT) if revision else (ROOT/path).read_bytes()
            (dest/path.name).write_bytes(contents)


def start(browser, source):
    page = browser.new_page(viewport={"width":1340,"height":820}, offline=True, reduced_motion='reduce', service_workers='block')
    local = source.resolve().as_uri() + '/'
    page.route('**/*', lambda route: route.continue_() if route.request.url.startswith(local) else route.abort())
    page.on("pageerror", lambda error: print("Page error:", error, flush=True))
    page.add_init_script(script=SHIM)
    page.goto((source/'transcript.html').resolve().as_uri())
    page.evaluate("settle()")
    return page


def timings(browser, source, count):
    p = start(browser, source)
    try:
        return p.evaluate(r"""async n => {
          window.fixture=make(n);
          const first=fresh(true), m={};
          const t=performance.now();
          m.initial=measureLayout(()=>send('document',first));
          m.hostReady=+(window.readyAt-t).toFixed(1);
          await settle();
          m.initialFrames=+(performance.now()-t).toFixed(1);
          m.initialNodes=$('#lines').getElementsByTagName('*').length;
          m.initialControls=$$('#lines .rowtools').length;
          const mid=Math.floor(n*.55);
          const jump=()=>host('focus',{id:lines[mid].uid});
          m.jump=measureLayout(jump);await settle();
          const anchor=row(mid), y=list.scrollTop, top=anchor.getBoundingClientRect().top;
          const same=fresh();
          m.refresh=measureLayout(()=>send('document',same));await settle();
          m.retained=anchor===row(mid);
          m.refreshShift=Math.abs(row(mid).getBoundingClientRect().top-top);
          m.scrollShift=Math.abs(list.scrollTop-y);
          fixture.lines[mid].t+=' · 已修订';
          fixture.lines[mid].edited=true;
          const changed=fresh();
          m.oneEdit=measureLayout(()=>send('document',changed));await settle();
          m.search=measureLayout(()=>change($('#search'),'唯一索引'));await settle();
          if ($$('#lines .line').length!==1) throw new Error('search must include the tail');
          m.clear=measureLayout(()=>change($('#search'),''));await settle();
          m.searchAll=measureLayout(()=>change($('#search'),'进度'));await settle();
          m.allMatches=$$('#lines mark').length;
          m.errors=outgoing.filter(m=>m.method==='log');
          if (m.errors.length || m.allMatches!==n || !window.readyAt) throw new Error(JSON.stringify(m));
          return m;
        }""",count)
    finally:
        p.close()


def regression(browser, source, count):
    """Exercise the shipped page and its actual controls; every bridge reply is local."""
    page = start(browser, source)
    page.set_default_timeout(5000)
    js = page.evaluate
    try:
        js(r"""async n=>{
          window.fixture=make(n);
          window.mid=Math.floor(n*.6);
          window.late=n-2;
          window.jumpTo=i=>host('focus',{id:lines[i].uid});
          window.visible=i=>{
            const item=row(i), v=list.getBoundingClientRect(), r=item?.getBoundingClientRect();
            return !!item?.querySelector('.rowtools') && r.bottom>v.top && r.top<v.bottom;
          };
          window.lastCall=method=>outgoing.findLast(m=>m.method===method)?.args;
          window.header=i=>row(i)?.querySelector('.rowtools');
          window.seekTo=i=>{change(seek,lines[i].a);seek.dispatchEvent(new Event('change'))};
          send('document',fresh(true));await settle();
          check(lastCall('rendered')?.revision===doc.revision,'entry acknowledged');
          check($$('#lines .bodytext').length===n&&row(late).innerText.includes('唯一索引'),'all bodies present');
          check(visible(0)&&$$('#lines .rowtools').length<80,'bounded control count on open');
          check(!row(late).querySelector('x'),'escaped body');
          jumpTo(mid);await settle();
          check(current===mid&&visible(mid)&&row(mid).matches('[aria-current=true]'),'host focus to distant row');
          const a=row(mid), t=a.getBoundingClientRect().top;
          send('document',fresh());await settle();
          check(a===row(mid)&&Math.abs(a.getBoundingClientRect().top-t)<2,'stable row and position on refresh');
          fixture.lines[3].t+='增加段落。'.repeat(40);
          send('document',fresh());await settle();
          check(Math.abs(a.getBoundingClientRect().top-t)<2,'anchor survives earlier text growth');
          const keep=doc.revision;
          send('document',{...fresh(),id:'stale',revision:keep-1});
          check(doc.revision===keep&&doc.id===fixture.id,'stale document ignored');
          window.beforeSearch=row(mid).getBoundingClientRect().top;
        }""", count)
        page.keyboard.press("Control+f")
        page.locator("#search").fill("唯一索引")
        js("""()=>{check(document.activeElement===$('#search')&&ids().length===1&&visible(late)&&
            row(late).querySelector('mark').textContent==='唯一索引','keyboard search reaches last page')}""")
        page.keyboard.press("Escape")
        js(r"""async ()=>{
          await settle();
          check(Math.abs(row(mid).getBoundingClientRect().top-beforeSearch)<2&&visible(mid),'search clear restores anchor');
          change($('#search'),'唯一索引');
        }""")
        page.locator("#search").press('Enter')
        js(r"""async ()=>{
          check(lastCall('audio').ids.join()===lines[late].uid&&current===late&&playing(),'result playback uses exact full-document IDs');
          $('#clearSearch').click(); list.focus();jumpTo(mid);
          row(mid).querySelector('.fav').click();
          $('#stars').click();await settle();
          check(ids().length===1&&row(mid).querySelector('.fav.active'),'favorites filter and restore');
          $('#stars').click();await settle();
          $('#speakerToggle').click();$('#people [data-person="2"]').click();await settle();
          check(ids().length===lines.filter(l=>l.p===2).length&&queue().every(i=>lines[i].p===2),'speaker view and playback filter');
          $('#onlyView').click();
          check(ids().length===lines.length&&queue().length<lines.length,'independent view filter');
          $('#onlyListen').click();
          check(queue().length===lines.length,'independent listen filter');
          $('#clear').click();await settle();
          host('participants',{ids:[lines[late].uid,lines[mid].uid],label:'合成筛选'});
          check(ids().join()===[mid,late].join()&&visible(mid),'host participant filter');
          row(mid).querySelector('.context').click();
          check(lastCall('audio').ids.length===3&&!!row(mid-1)&&!!row(mid+1),'temporarily show surrounding context');
          $('#noticeBtn').click();check(!row(mid-1)&&!row(mid+1),'context restores filters');
          $('#clear').click();await settle();
          jumpTo(late);await settle();
          row(late).querySelector('.stamp').click();
          check(playing()&&current===late,'play from distant timestamp');
          send('player',{active:true,paused:false,opening:false,run,pos:lines[mid].a*1000});await settle();
          check(current===mid&&visible(mid)&&row(mid).querySelector('.playing em').textContent==='播放中','player follows distant event');
          list.dispatchEvent(new WheelEvent('wheel'));
          list.scrollTop=0;await settle();
          send('player',{active:true,paused:false,opening:false,run,pos:lines[late].a*1000});await settle();
          check(manual&&list.scrollTop===0&&!$('#back').hidden,'manual reading suspends follow');
          $('#back').click();await settle();
          check(visible(late)&&!manual,'return to playback location');
          seekTo(4);await settle();
          check(current===4&&visible(4)&&lastCall('audio').ms===12000,'seek bar jumps back');
          host('playLine',{id:lines[mid].uid});await settle();
          check(current===mid&&visible(mid)&&lastCall('audio').ids.join()===lines[mid].uid,'host playLine');
          send('completed',{run});await settle();list.focus();
        }""")
        page.keyboard.press('ArrowDown')
        js("async()=>{await settle();check(current===mid+1&&visible(mid+1),'keyboard next sentence')}")
        page.keyboard.press('ArrowUp')
        js(r"""async()=>{
          await settle();check(current===mid&&visible(mid),'keyboard previous sentence');
          row(mid).querySelector('.edit').click();
          window.editor=row(mid).querySelector('textarea');
          change(editor,'合成草稿，不能覆盖。');
          editor.setSelectionRange(2,5,'backward');
          const original=lines[mid].t;
          const snapshot=fresh();snapshot.lines[mid].draft='较早的回执';snapshot.lines[mid].draftBase=original;
          send('document',snapshot);await settle();
          check(editor.isConnected&&document.activeElement===editor&&editor.selectionStart===2&&editor.selectionEnd===5&&
             editor.selectionDirection==='backward'&&editor.value==='合成草稿，不能覆盖。'&&drafts[mid].original===original,
             'newer draft and selection survive delayed refresh');
          list.scrollTop=0;await settle();
          check(editor.isConnected&&document.activeElement===editor,'active editor pinned while scrolled away');
          row(mid).scrollIntoView({block:'center'});await settle();
          change($('#search'),'唯一索引');check(!row(mid)&&editing===mid,'filter hides but retains draft');
          $('#clearSearch').click();await settle();
          check(row(mid).querySelector('textarea').value==='合成草稿，不能覆盖。','filtered draft restored');
          row(mid).querySelector('textarea').focus();
        }""")
        page.keyboard.press('Control+s')
        js(r"""async()=>{
          await settle();
          check(lastCall('edit').uid===lines[mid].uid&&lastCall('edit').text==='合成草稿，不能覆盖。'&&editing===-1&&
             row(mid).querySelector('.bodytext').textContent===lastCall('edit').text,'keyboard save targets original UID');
          jumpTo(mid);await settle();row(mid).querySelector('.edit').click();
          change(row(mid).querySelector('textarea'),'不保存');row(mid).querySelector('.cancel').click();await settle();
          check(editing===-1&&!row(mid).querySelector('textarea')&&lastCall('draft').text===null,'draft cancellation');
          const choice=Math.floor((lines.length-1)/9)*9;
          for(const [i,accept] of [[choice,true],[choice-9,false]]){
            jumpTo(i);await settle();
            const who=lines[i].advisoryId;
            row(i).querySelector('[data-voice-choice='+(accept?'accept':'reject')+']').click();await settle();
            const sent=lastCall('resolveCandidate');
            check(sent.uid===lines[i].uid&&sent.person===who&&sent.accept===accept&&!row(i).querySelector('.advisoryChoice')&&
                  (accept?!!row(i).querySelector('.idBadge.marked'):lines[i].rejected.includes(who)),
                  'single candidate '+(accept?'accept':'reject'));
          }
          jumpTo(mid);await settle();$('#batch').click();await settle();
          row(mid).querySelector('.rowPick').click();
          check(panel.picks.has(mid)&&row(mid).classList.contains('picked'),'manual multi-select');
          row(7).scrollIntoView({block:'center'});await settle();
          check(!row(7).querySelector('.rowPick').hidden,'newly realized selection controls');
          row(7).querySelector('.rowPick').click();send('document',fresh());await settle();
          check(panel.picks.has(7)&&panel.picks.has(mid)&&!$('#identity').hidden,'batch preserved on compatible refresh');
          row(mid).scrollIntoView({block:'center'});await settle();
          check(row(mid).querySelector('.rowPick').checked,'rehydrated selection state');
          $('#identityClose').click();
          $('#export').click();
          $('#pop button').click();
          check(lastCall('export').ids.length===lines.length,'full export request not viewport-limited');
          jumpTo(1);await settle();
          const deep=Math.floor(lines.length*.77);
          row(deep).querySelector('.linePreview').focus();await settle();
          check(row(deep).contains(document.activeElement)&&!!header(deep),'keyboard focus realizes controls');
          list.focus();
          for(const fraction of [.92,.1,.84,.33,.15,.56,.2,.99]){
            list.scrollTop=list.scrollHeight*fraction;await settle();
            const rect=list.getBoundingClientRect();
            const items=$$('#lines .line').filter(e=>e.getBoundingClientRect().bottom>rect.top&&e.getBoundingClientRect().top<rect.bottom);
            check(items.length>0&&items.every(e=>!!e.querySelector('.rowtools'))&&$$('#lines .rowtools').length<80,
              'rapid scroll '+fraction+' has complete and bounded controls');
          }
          jumpTo(mid);await settle();row(mid).querySelector('.edit').click();
          change(row(mid).querySelector('textarea'),'保留重排前的文字');
          const id=lines[mid].uid;
          fixture.lines.splice(5,1);send('document',fresh());await settle();
          check(lines[editing].uid===id&&document.activeElement.value==='保留重排前的文字','editor follows UID through row deletion');
          row(editing).querySelector('.cancel').click();await settle();
          fixture.readOnly=true;send('document',fresh());await settle();
          check(!$('#lines .edit')&&!$('#lines [data-voice-choice]')&&$('#batch').disabled,'read-only actions absent');
          fixture=make(16,'fixture-B');send('document',fresh(true));await settle();
          check($$('#lines .rowtools').length===16&&editing===-1&&!Object.keys(drafts).length&&list.scrollTop===0,
             'short transcript and recording switch');
          fixture=make(0,'fixture-C');send('document',fresh(true));await settle();
          check(!!$('#toolsEmpty')&&!$('#lines .line'),'empty transcript');
          send('forget',{id:doc.id,revision:++serial});await settle();
          check(!doc&&!$('#lines').children.length,'forget discards controls and cache');
          check(!outgoing.some(m=>m.method==='log'),'no page or bridge exceptions');
        }""")

        page.set_viewport_size({'width':590,'height':710})
        page.emulate_media(reduced_motion='no-preference')
        js(r"""async n=>{
          window.fixture=make(n,'fixture-narrow');
          const persisted={stars:[fixture.lines[mid].uid],pos:fixture.lines[mid].a};
          localStorage.setItem(storageKey+fixture.id,JSON.stringify(persisted));
          send('document',fresh(true));await settle();
          check(visible(mid)&&current===mid&&stars.has(mid),'restored saved position and favorite on narrow entry');
          row(mid).querySelector('.stamp').click();
          send('player',{active:true,paused:false,opening:false,run,pos:lines[late].a*1000});
          await settle();
          check(visible(late)&&current===late,'long jump with normal motion');
          list.scrollTop=0;await settle();
          const anchor=Math.floor(n*.36);
          const r=row(anchor), initial=r.getBoundingClientRect().top-list.getBoundingClientRect().top;
          list.scrollTop+=initial-48;
          const y=r.getBoundingClientRect().top;await settle();
          check(visible(anchor)&&Math.abs(y-r.getBoundingClientRect().top)<2,'wrapped controls do not displace the reader');
          const text=r.querySelector('.bodytext').firstChild;
          const selection=window.getSelection(),range=new Range();
          range.setStart(text,0);range.setEnd(text,2);selection.removeAllRanges();selection.addRange(range);
          list.scrollTop=0;await settle();r.scrollIntoView({block:'center'});await settle();
          check(selection.toString()==='合成','text selection survives control recycling');
          selection.removeAllRanges();
          const source=row(late-25).querySelector('.linePreview');
          list.focus();source.focus();await settle();
          check(row(late-25).contains(document.activeElement)&&document.activeElement.matches('.avatar'),
              'forward focus lands on first control');
          row(1).querySelector('.linePreview').focus();await settle();
          check(row(1).contains(document.activeElement)&&document.activeElement.matches('.extra'),
              'backward focus lands on last control');
          jumpTo(mid);await settle();
          row(mid).querySelector('.extra').click();
          check(!$('#pop').hidden&&row(mid).contains(lastMenu),'row actions menu opens');
          list.scrollTop=0;await settle();
          check($('#pop').hidden&&!lastMenu,'row actions menu closes when scrolled away');
          change($('#search'),'不存在的合成词');check(!!$('#emptyClear'),'empty filter');
          $('#emptyClear').click();await settle();
          check($$('#lines .bodytext').length===n,'clear empty filter restores full document');
          send('deactivate',{revision:doc.revision});await settle();
          check(!playing()&&outgoing.every(m=>m.method!=='log'),'deactivation cleanly stops playback state');
        }""", count)
        checks=js("checks")
        print(json.dumps({'checks':len(checks),'passed':checks}),flush=True)
    finally:
        page.close()


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--baseline',help='optional local git revision for comparison')
    parser.add_argument('--rows',type=int,default=2000)
    parser.add_argument('--runs',type=int,default=3)
    parser.add_argument('--browser',choices=['msedge','chromium'],default='msedge')
    mode=parser.add_mutually_exclusive_group()
    mode.add_argument('--timings-only',action='store_true')
    mode.add_argument('--checks-only',action='store_true')
    args=parser.parse_args()
    if args.rows < 200 or args.runs < 1:
        parser.error("requires at least 200 rows and one run")
    with tempfile.TemporaryDirectory(prefix="transcript-test-") as folder, sync_playwright() as pw:
        sources = {'current': Path(folder)/'current'}
        snapshot(sources['current'])
        if args.baseline:
            sources = {'baseline':Path(folder)/'baseline', **sources}
            snapshot(sources['baseline'],args.baseline)
        browser = pw.chromium.launch(channel=args.browser if args.browser=='msedge' else None,
            headless=True, args=['--disable-background-networking','--no-first-run','--disable-sync','--disable-component-update'])
        print(json.dumps({'browser':args.browser, 'version':browser.version, 'rows':args.rows,
                          'runs':args.runs, 'baseline':args.baseline}),flush=True)
        try:
            if args.checks_only:
                return regression(browser,sources['current'],args.rows)
            samples={name:[] for name in sources}
            for _ in range(args.runs):
                for name,source in sources.items():
                    sample=timings(browser,source,args.rows)
                    print(json.dumps({'source':name,'sample':sample}),flush=True)
                    samples[name].append(sample)
            for name,items in samples.items():
                result={key:statistics.median(row[key] for row in items) for key in items[0]
                        if type(items[0][key]) in (int,float)}
                print(json.dumps({'source':name,'median':result}),flush=True)
            if not args.timings_only:
                regression(browser,sources['current'],args.rows)
        finally:
            browser.close()


if __name__=='__main__':
    main()
