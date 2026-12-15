(()=>{
  'use strict';
  if(window.top!==window) return;
  let host=null,timer=0,ended=false,checking=false;
  function remove(){clearTimeout(timer);timer=0;host?.remove();host=null;}
  function show(){
    if(host?.isConnected)return;
    host=document.createElement('div');
    host.dataset.vesperRefresh='';
    host.setAttribute('role','status');
    host.style.cssText='all:initial!important;position:fixed!important;inset:0!important;pointer-events:none!important;z-index:2147483647!important;';
    const root=host.attachShadow({mode:'closed'});
    const style=document.createElement('style');
    style.textContent=`
      :host{color:#dbe4d0;font:12px system-ui,sans-serif}
      *{pointer-events:none!important}
      .edge{position:absolute;inset:2px;border:2px solid #b5c8a0;border-radius:10px;box-shadow:inset 0 0 12px #849d7530;overflow:hidden}
      .wave{position:absolute;left:-15%;right:-15%;bottom:-10px;height:40px;opacity:.66;transform:translateX(-3%);animation:flow 5s ease-in-out infinite alternate}
      .wave:nth-child(2){opacity:.35;bottom:-16px;animation-duration:7s;animation-direction:alternate-reverse}
      @keyframes flow{to{transform:translateX(3%) translateY(-3px)}}
      .status{position:absolute;top:9px;left:50%;transform:translateX(-50%);max-width:90vw;white-space:nowrap;background:#263629;color:#dbe4d0;border:1px solid #83987a;border-radius:18px;padding:5px 13px;font:500 12px system-ui,sans-serif}
      .dot{display:inline-block;width:6px;height:6px;border-radius:50%;background:#c2d2a9;margin-right:8px;vertical-align:1px}
      :host([data-still]) .wave{animation:none}
      @media(prefers-reduced-motion:reduce){.wave{animation:none}}
    `;
    const edge=document.createElement('div');edge.className='edge';
    const svgNS='http://www.w3.org/2000/svg';
    for(let i=0;i<2;i++){
      const svg=document.createElementNS(svgNS,'svg');svg.setAttribute('class','wave');svg.setAttribute('viewBox','0 0 400 40');svg.setAttribute('preserveAspectRatio','none');
      const path=document.createElementNS(svgNS,'path');path.setAttribute('d','M0 22 Q25 10 50 22 T100 22 T150 22 T200 22 T250 22 T300 22 T350 22 T400 22');path.setAttribute('fill','none');path.setAttribute('stroke','#c5d5a9');path.setAttribute('stroke-width','1.7');path.setAttribute('vector-effect','non-scaling-stroke');svg.append(path);edge.append(svg);
    }
    const status=document.createElement('div');status.className='status';
    const dot=document.createElement('span');dot.className='dot';
    status.append(dot,document.createTextNode('VESPER · Waiting for link'));
    root.append(style,edge,status);document.documentElement.append(host);
    chrome.storage.sync.get({motion:'animate'}).then(p=>{if(host)host.toggleAttribute('data-still',p.motion==='still');}).catch(()=>{});
  }
  async function check(){
    if(ended||checking)return;
    checking=true;
    try{
      const r=await chrome.runtime.sendMessage({type:'refresh-page-status'});
      if(ended)return;
      if(r?.active){show();timer=setTimeout(check,1200);}else remove();
    }catch{remove();}
    finally{checking=false;}
  }
  window.addEventListener('pagehide',()=>{ended=true;remove();});
  window.addEventListener('pageshow',()=>{ended=false;void check();});
  void check();
})();