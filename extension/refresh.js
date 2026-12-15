'use strict';
(async()=>{
  const ticket=location.hash.slice(1);
  const result=await chrome.runtime.sendMessage({type:'refresh-claim',ticket}).catch(()=>null);
  if(!result?.ok)document.getElementById('refresh-status').textContent='Capture unavailable. Return to VESPER and try again or enter the link manually.';
})();