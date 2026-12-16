// An embedded player can be deliberately pointer-inert while its parent owns
// all the visible playback controls. A companion inside that frame cannot
// receive clicks. Use a small parent-side perch for those embeds only.
globalThis.VesperEmbeddedCompanion = (() => {
  'use strict';
  const SIZE = 44;
  function supported(address) {
    try {
      const url = new URL(address);
      return url.origin === 'https://player.vimeo.com' && /^\/video\/\d+$/.test(url.pathname) && !url.username && !url.password;
    } catch { return false; }
  }
  function position(rect, width, height, clear) {
    const candidates = [
      {x:rect.right-SIZE-10,y:rect.top-SIZE+5},
      {x:rect.left+10,y:rect.top-SIZE+5},
      {x:rect.right+4,y:rect.top+4},
      {x:rect.left-SIZE-4,y:rect.top+4}
    ];
    return candidates.find(p=>p.x>=4&&p.y>=4&&p.x+SIZE<=width-4&&p.y+SIZE<=height-4&&clear(p))||null;
  }
  function start({signal, hidden, notice, send}) {
    let target=null, host=null, button=null, art=null, frame=0, drag=null, offset=null, busy=false;
    const observed=new Set();
    const observer=new ResizeObserver(schedule);
    function schedule() { if(!frame&&!signal.aborted) frame=requestAnimationFrame(update); }
    function suppress(child, enabled) {
      if (!child) return;
      try { child.contentWindow?.postMessage({type:'vesper-parent-perch',enabled},new URL(child.src).origin); } catch {}
    }
    function remove() {
      suppress(target,false);
      target=null; offset=null; drag=null;
      host?.remove(); host=null; button=null; art=null;
    }
    function candidates() {
      const frames=[...document.querySelectorAll('iframe[src]')].filter(el=>supported(el.src));
      for(const el of observed) if(!frames.includes(el)){observer.unobserve(el);observed.delete(el);}
      for(const el of frames) if(!observed.has(el)){observed.add(el);observer.observe(el);}
      return frames.map(el=>{
        const r=el.getBoundingClientRect();
        if(r.width<220||r.height<120||r.bottom<40||r.top>innerHeight-40||r.right<40||r.left>innerWidth-40)return null;
        // Ordinary clickable video frames retain their own companion.
        let blocked=false, anchor=el;
        for(let node=el, depth=0;node&&depth<5;node=node.parentElement,depth++){
          if(getComputedStyle(node).pointerEvents==='none'){blocked=true;anchor=node;}
          if(blocked&&node.parentElement){
            const outer=node.parentElement.getBoundingClientRect();
            if(Math.abs(outer.width-r.width)<12&&Math.abs(outer.height-r.height)<12)anchor=node.parentElement;
          }
        }
        if(!blocked)return null;
        const bounds=anchor.getBoundingClientRect();
        return {el,r:bounds,area:Math.max(0,Math.min(bounds.bottom,innerHeight)-Math.max(bounds.top,0))*Math.max(0,Math.min(bounds.right,innerWidth)-Math.max(bounds.left,0))};
      }).filter(Boolean).sort((a,b)=>b.area-a.area);
    }
    function clear({x,y}) {
      if(document.querySelector('dialog:modal,[popover]:popover-open'))return false;
      // Never put a new target on another button or a page's interactive link.
      return ![8,22,36].some(dx=>(document.elementsFromPoint(x+dx,y+22)||[]).some(el=>
        el!==host&&el!==target&&el.closest?.('button,a[href],input,select,textarea,[role=button]')));
    }
    function build() {
      host=document.createElement('div');
      host.style.cssText='all:initial;position:fixed;width:44px;height:44px;z-index:2147483647;pointer-events:none;';
      const root=host.attachShadow({mode:'closed'});
      button=document.createElement('button');
      button.type='button'; button.title='Choose media in VESPER'; button.setAttribute('aria-label',button.title);
      button.style.cssText='all:initial;display:block;position:relative;width:44px;height:44px;cursor:pointer;pointer-events:auto;touch-action:none;border-radius:8px;';
      art=document.createElement('span');
      art.style.cssText='display:block;width:44px;height:44px;pointer-events:none;background-image:url("'+chrome.runtime.getURL('icons/vesper-companion-atlas.png')+'");background-size:440px 660px;background-position:-44px 0;';
      const css=document.createElement('style'); css.textContent='button:focus-visible{outline:2px solid #8eab85;outline-offset:1px}button:hover{filter:brightness(1.12)}';
      button.append(art);root.append(css,button);document.documentElement.append(host);
      button.addEventListener('pointerdown',e=>{
        if(e.button!==0||!e.isPrimary||!e.isTrusted||!target)return;
        const b=host.getBoundingClientRect();
        drag={id:e.pointerId,x:e.clientX,y:e.clientY,dx:e.clientX-b.left,dy:e.clientY-b.top,moved:false};
        button.setPointerCapture(e.pointerId);
      });
      button.addEventListener('pointermove',e=>{
        if(!drag||drag.id!==e.pointerId||!target)return;
        if(Math.hypot(e.clientX-drag.x,e.clientY-drag.y)>5)drag.moved=true;
        if(drag.moved){const r=target.getBoundingClientRect();offset={x:e.clientX-drag.dx-r.left,y:e.clientY-drag.dy-r.top};schedule();}
      });
      button.addEventListener('pointercancel',()=>{drag=null;});
      button.addEventListener('click',async e=>{
        const moved=drag?.moved;drag=null;
        if(moved||!e.isTrusted||!target||busy||hidden())return;
        const url=target.src;
        busy=true;
        notice('Opening media in VESPER…');
        try {
          const reply=await send({type:'embedded-media-review',url});
          notice(reply?.ok?'Choose media in VESPER':reply?.message||'VESPER could not open this embedded player.');
        } catch {notice('VESPER could not open this embedded player.');}
        finally{busy=false;}
      });
    }
    function update() {
      frame=0;
      if(signal.aborted||hidden()||document.hidden||document.fullscreenElement){remove();return;}
      const next=candidates()[0];
      if(!next){remove();return;}
      if(target!==next.el){remove();target=next.el;}
      let p=offset?{x:Math.max(4,Math.min(innerWidth-SIZE-4,target.getBoundingClientRect().left+offset.x)),y:Math.max(4,Math.min(innerHeight-SIZE-4,target.getBoundingClientRect().top+offset.y))}:position(next.r,innerWidth,innerHeight,clear);
      if(!p){remove();return;}
      if(!host){build();suppress(target,true);}
      host.style.left=Math.round(p.x)+'px';host.style.top=Math.round(p.y)+'px';
    }
    const changes=new MutationObserver(records=>{if(records.some(record=>record.type==='childList'&&
      [...record.addedNodes,...record.removedNodes].some(node=>node.nodeType===1&&(node.matches?.('iframe')||node.querySelector?.('iframe')))
      || record.type==='attributes'&&record.target.tagName==='IFRAME'))schedule();});
    changes.observe(document.documentElement,{childList:true,subtree:true,attributes:true,attributeFilter:['src']});
    window.addEventListener('scroll',schedule,{passive:true,capture:true,signal});
    window.addEventListener('resize',schedule,{passive:true,signal});
    window.addEventListener('pageshow',schedule,{signal});
    document.addEventListener('visibilitychange',schedule,{signal});
    document.addEventListener('fullscreenchange',schedule,{signal});
    document.addEventListener('pointerover',schedule,{passive:true,signal});
    document.addEventListener('load',e=>{if(e.target===target)suppress(target,true);schedule();},{capture:true,signal});
    chrome.storage.onChanged.addListener(schedule);
    signal.addEventListener('abort',()=>{remove();changes.disconnect();observer.disconnect();cancelAnimationFrame(frame);try{chrome.storage.onChanged.removeListener(schedule);}catch{}},{once:true});
    schedule();
    return schedule;
  }
  return Object.freeze({supported,position,start});
})();
