// Real built Settings UI and owned Host HTTP; synthetic validated HTTPS proxy.
// Secret-bearing fixture input is stdin only; never screenshots/traces/raw errors.
import assert from 'node:assert/strict';
import http from 'node:http';
import { createRequire } from 'node:module';
const require=createRequire(import.meta.url);
let input=''; for await (const chunk of process.stdin) input+=chunk;
const config=JSON.parse(input); input='';
const publicOrigin='https://api-credential-fixture.example.test';
const {chromium}=require(process.env.PLAYWRIGHT_MODULE);
let browser;
try {
 browser=await chromium.launch({headless:true,executablePath:process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH});
 const context=await browser.newContext();
 await context.addCookies(['dvr_session','dvr_csrf'].map(name=>({name,value:config[name],url:publicOrigin,secure:true,httpOnly:name==='dvr_session',sameSite:'Lax'})));
 await context.route('**/*',async route=>{
  const request=route.request(),url=new URL(request.url());
  if(url.origin!==publicOrigin) return route.abort();
  const target=new URL(config.origin);
  const headers={...request.headers(),host:target.host,'x-forwarded-proto':'https','x-forwarded-host':new URL(publicOrigin).host};
  const response=await new Promise((resolve,reject)=>{
   const req=http.request({hostname:'127.0.0.1',port:target.port,path:url.pathname+url.search,method:request.method(),headers},res=>{
    const chunks=[];let size=0;
    res.on('data',b=>{size+=b.length;if(size>2000000){res.destroy();reject(Error('bound'));}else chunks.push(b);});
    res.on('end',()=>resolve({status:res.statusCode,headers:res.headers,body:Buffer.concat(chunks)}));
    res.on('error',reject);
   });
   req.setTimeout(15000,()=>req.destroy());req.on('error',reject);req.end(request.postDataBuffer());
  });
  const reply={...response.headers};delete reply['transfer-encoding'];delete reply['connection'];delete reply['content-length'];delete reply['set-cookie'];
  await route.fulfill({status:response.status,headers:reply,body:response.body});
 });
 const page=await context.newPage();await page.goto(publicOrigin+'/settings');
 const advanced=page.getByText('Advanced · API credentials',{exact:true});
 await advanced.click();
 const section=page.locator('section').filter({has:page.getByRole('heading',{name:'API credentials',exact:true})});
 await section.getByRole('textbox',{name:'Credential name',exact:true}).fill('Real browser reader');
 await section.getByRole('button',{name:'Create API credential',exact:true}).click();
 const token=page.getByRole('textbox',{name:'API credential token',exact:true});
 await token.waitFor();
 assert.match(await token.inputValue(),/^[0-9a-f]{32}\.[0-9a-f]{64}$/);
 await page.getByRole('button',{name:'Close token',exact:true}).click();
 assert.equal(await token.count(),0);
 const row=section.getByRole('article').filter({has:page.getByRole('heading',{name:'Real browser reader',exact:true})});
 await row.waitFor();
 page.once('dialog',dialog=>dialog.accept());
 await row.getByRole('button',{name:'Revoke credential',exact:true}).click();
 await row.getByText(/^Revoked /).waitFor();
 assert.equal(await row.getByRole('button',{name:'Revoke credential',exact:true}).count(),0);
 await page.reload();await advanced.click();await section.getByRole('article').filter({has:page.getByRole('heading',{name:'Real browser reader',exact:true})}).getByText(/^Revoked /).waitFor();
 assert.equal(await token.count(),0);
 console.log(JSON.stringify({passed:true,count:1,label:'real-settings-owned-host-synthetic-https-proxy'}));
} catch {console.log(JSON.stringify({passed:false,failure:'real-settings-browser-failed'}));process.exitCode=1;}
finally {if(browser)await browser.close();}
