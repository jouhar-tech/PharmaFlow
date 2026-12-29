// From repository root: npm install --no-save playwright && npx playwright install chromium
// node --test tests/invoice-frame.cjs
const {test}=require('node:test');
const assert=require('node:assert/strict');
const fs=require('node:fs');
const {chromium}=require('playwright');
const root='PharmaFlow/';
for (const mode of ['landscape','portrait','cover','multi','hidden']) {
 test('camera crop '+mode,async t=>{
  const browser=await chromium.launch({executablePath:process.env.CHROME_PATH});
  t.after(()=>browser.close());
  const page=await browser.newPage();
  page.setDefaultTimeout(3500);
  page.on('pageerror',e=>console.error(e.message));
  await page.setContent(fs.readFileSync(root+'Views/Shared/_InvoiceCapture.cshtml','utf8'));
  await page.evaluate(async mode=>{
   document.querySelector('#invoiceCaptureAntiForgeryToken').innerHTML='<input name="__RequestVerificationToken" value="test">';
   document.querySelector('#pharmaCameraModal').hidden=false;
   const video=document.querySelector('video'),frame=document.querySelector('#pharmaCameraFrame');
   const source=document.createElement('canvas');
   source.width=800;source.height=1200;
   const ctx=source.getContext('2d');
   ctx.fillStyle='red';ctx.fillRect(0,0,800,1200);
   ctx.fillStyle='lime';ctx.fillRect(200,450,400,300);
   video.style.cssText='position:fixed;left:10px;top:30px;width:400px;height:800px;object-fit:contain';
   frame.style.cssText='position:fixed;left:110px;top:355px;width:200px;height:150px';
   if(mode==='cover'){
    video.style.height='400px';video.style.objectFit='cover';frame.style.top='155px';
   }
   if(mode==='portrait'){
    frame.style.cssText='position:fixed;left:135px;top:330px;width:150px;height:200px';
   }
   if(mode==='hidden')frame.style.display='none';
   video.srcObject=source.captureStream(10);await video.play();
   window.uploads=[];window.alert=msg=>window.warning=msg;
   window.fetch=async(url,options)=>{
    if(url!=='/InvoiceCapture/ParseWithVision')throw Error(url);
    const bitmap=await createImageBitmap(options.body.get('invoice'));
    const c=document.createElement('canvas');c.width=bitmap.width;c.height=bitmap.height;
    const g=c.getContext('2d');g.drawImage(bitmap,0,0);
    const pixels=g.getImageData(0,0,c.width,c.height).data;
    let red=0;
    for(let i=0;i<pixels.length;i+=4)if(pixels[i]>pixels[i+1])red++;
    window.uploads.push([c.width,c.height,red]);
    return new Response(JSON.stringify({redirectUrl:'/test',importId:42}));
   };
  },mode);
  await page.addScriptTag({path:process.env.SCAN_JS||root+'wwwroot/js/invoice-capture.js'});
  const click=id=>page.evaluate(id=>document.getElementById(id).click(),id);
  await click('pharmaCameraShutter');
  if(mode==='hidden'){
   assert.match(await page.evaluate(()=>window.warning),/frame/);return;
  }
  await page.waitForFunction(()=>!document.querySelector('#pharmaCameraDone').hidden);
  if(mode==='multi'){
   await page.evaluate(()=>document.querySelector('#pharmaCameraFrame').style.width='100px');
   await click('pharmaCameraShutter');
   await page.waitForFunction(()=>document.querySelector('#pharmaCameraDone').getAttribute('aria-label').includes('2 pages'));
  }
  await click('pharmaCameraDone');
  const size=mode==='portrait'?[300,400]:[400,300];
  if(mode!=='multi'){
   await page.waitForFunction(()=>document.querySelector('#invoiceScannerImage').naturalWidth);
   assert.deepEqual(await page.evaluate(()=>{const im=document.querySelector('#invoiceScannerImage');return [im.naturalWidth,im.naturalHeight]}),size);
   await click('invoiceScannerUse');
  }
  await page.waitForFunction(n=>window.uploads.length===n,mode==='multi'?2:1);
  const files=await page.evaluate(()=>window.uploads);
  assert.deepEqual(files[0].slice(0,2),size);
  if(mode!=='portrait')assert.equal(files[0][2],0);
  if(mode==='multi')assert.deepEqual(files[1],[200,300,0]);
 });
}
