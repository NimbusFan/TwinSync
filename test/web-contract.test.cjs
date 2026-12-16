'use strict';
const fs = require('fs');
const path = require('path');
const cp = require('child_process');
const assert = require('assert/strict');
const stage = path.resolve(process.argv[2]);
const port = JSON.parse(fs.readFileSync(path.join(stage, 'ready.json'), 'utf8')).port;
const profile = path.join(stage, 'edge-profile');
const wait = ms => new Promise(resolve => setTimeout(resolve, ms));
let browser, socket;
(async () => {
  const executable = ['C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe', 'C:/Program Files/Microsoft/Edge/Application/msedge.exe'].find(fs.existsSync);
  if (!executable) throw new Error('Microsoft Edge was not found.');
  browser = cp.spawn(executable, ['--headless=new', '--no-first-run', '--disable-background-networking', '--remote-debugging-port=0', `--user-data-dir=${profile}`, 'about:blank'], {windowsHide:true, stdio:'ignore'});
  const marker = path.join(profile, 'DevToolsActivePort');
  for (let i=0; i<100 && !fs.existsSync(marker); i++) await wait(100);
  const debugPort = Number(fs.readFileSync(marker, 'utf8').split('\n')[0]);
  const tabs = await (await fetch(`http://127.0.0.1:${debugPort}/json/list`)).json();
  socket = new WebSocket(tabs.find(tab => tab.type === 'page').webSocketDebuggerUrl);
  await new Promise(resolve => socket.addEventListener('open', resolve, {once:true}));
  let sequence = 0; const pending = new Map(); const errors = [];
  socket.addEventListener('message', event => {
    const data = JSON.parse(event.data);
    if (data.method === 'Runtime.exceptionThrown') errors.push(data.params.exceptionDetails);
    const callback = pending.get(data.id);
    if (callback) { pending.delete(data.id); data.error ? callback.reject(new Error(JSON.stringify(data.error))) : callback.resolve(data.result); }
  });
  const send = (method, params={}) => new Promise((resolve,reject) => {
    const id = ++sequence;
    const timer = setTimeout(() => { pending.delete(id); reject(new Error('No browser response to '+method)); }, 15000);
    pending.set(id,{resolve: value=>{clearTimeout(timer);resolve(value);},reject: error=>{clearTimeout(timer);reject(error);}});
    socket.send(JSON.stringify({id,method,params}));
  });
  const evaluate = async expression => { const result = await send('Runtime.evaluate',{expression,awaitPromise:true,returnByValue:true}); if(result.exceptionDetails) throw new Error(JSON.stringify(result.exceptionDetails)); return result.result.value; };
  const until = async expression => { for(let i=0;i<100;i++) { if(await evaluate(expression)) return; await wait(100); } throw new Error('Timed out: '+expression); };
  await send('Page.enable'); await send('Runtime.enable'); await send('Emulation.setDeviceMetricsOverride',{width:1440,height:1000,deviceScaleFactor:1,mobile:false});
  const motion = value => send('Emulation.setEmulatedMedia',{features:[{name:'prefers-reduced-motion',value}]});
  const checkStopped = async () => {
    await wait(160);
    const before = await evaluate('window.paints');
    await wait(280);
    assert.equal(await evaluate('window.paints'), before, 'Hidden or paused particles kept drawing');
  };
  const checkDrift = async () => {
    await until("document.documentElement.dataset.ambient === 'idle'");
    const before = await evaluate('window.paints');
    await wait(600);
    const count = (await evaluate('window.paints')) - before;
    assert(count > 0 && count <= 8, 'Expected a slow idle drift, got '+count+' paints in 600 ms');
  };
  const checkDirection = async direction => {
    await until(`document.documentElement.dataset.ambient === '${direction}' && document.querySelector('.connection-route .route-line')?.dataset.direction === '${direction}'`);
    assert(await evaluate(`!document.querySelector('.hero-copy p, .hero-copy .transfer-line') &&
      !document.querySelector('.hero-copy').textContent.includes('对方测试设备') &&
      document.querySelector('.connection-route').textContent.includes('对方测试设备')`),
      'Device names should appear only in the folders panel during transfer.');
    const frames = await evaluate(`(async () => {
      window.dots = [];
      await new Promise(resolve => setTimeout(resolve, 400));
      return window.dots;
    })()`);
    assert(frames.length >= 2 && frames[0].length >= 40 && frames[0].length <= 168);
    const sign = direction === 'upload' ? 1 : -1;
    for (let i = 1; i < frames.length; ++i) {
      const step = frames[i].map(([x, size], index) => {
        assert(size <= 4.8, 'Oversized particle');
        return (x - frames[i-1][index][0]) * sign;
      });
      // Ignore a point only when it wraps across the viewport boundary.
      assert(step.every(dx => (dx > 0 && dx <= 22) || dx < -1300), 'Incorrect particle movement on '+direction);
    }
  };
  await motion('no-preference');
  await send('Page.navigate',{url:`http://127.0.0.1:${port}/#history`});
  await until(`document.querySelector('#history-timeline')?.innerText.includes('可见的同步记录')`);
  assert(await evaluate(`document.querySelector('#history-timeline').innerText.includes('可见的文件记录')`));
  assert(await evaluate(`document.querySelector('#history-timeline').innerText.includes('同步 3 个文件') && document.querySelector('#history-timeline').innerText.includes('2.5 秒') && document.querySelector('#history-timeline').innerText.includes('8.00 KB')`),'History lost concrete sync statistics.');
  assert.equal(await evaluate('document.title'), '动态 · TwinSync');
  // Observe the real canvas calls, independently of the CSS arrow and direction label.
  await evaluate(`(() => {
    const ctx = document.querySelector('#ambient-particles').getContext('2d');
    const clear = ctx.clearRect.bind(ctx), draw = ctx.drawImage.bind(ctx);
    window.paints = 0; window.dots = [];
    ctx.clearRect = (...args) => {
      window.paints++;
      window.dots.push([]);
      if (window.dots.length > 15) window.dots.shift();
      clear(...args);
    };
    ctx.drawImage = (image, x, y, w, h) => {
      window.dots.at(-1).push([x,w]);
      draw(image,x,y,w,h);
    };
  })()`);
  await checkStopped();
  assert(!await evaluate(`activityStatsHtml({type:'sync',level:'warn',data:{failed:1}}).includes('没有需要传输的变更')`));
  assert(await evaluate(`(async () => {
    const original = api;
    try {
      let release;
      api = () => new Promise(resolve => { release = resolve; });
      const stale = loadHistory();
      let fail;
      api = () => new Promise((resolve, reject) => { fail = reject; });
      const latest = loadHistory();
      release({activity: []});
      await stale;
      const stillLoading = historyState.loading;
      fail(new Error('offline'));
      await latest;
      return stillLoading && !!document.querySelector('.history-notice') && document.querySelector('#history-timeline').innerText.includes('可见的同步记录');
    } finally { api = original; }
  })()`), 'Stale request cleared loading state or fallback hid recent events.');
  await evaluate(`document.querySelector('.history-notice button').click()`);
  await until(`!historyState.loading && !historyState.error && document.querySelector('#history-timeline').innerText.includes('可见的文件记录')`);
  await evaluate(`document.querySelector('[data-action="history-filter"][data-filter="file"]').click()`);
  await until(`document.querySelector('#history-timeline').innerText.includes('可见的文件记录')`);
  assert(!await evaluate(`document.querySelector('#history-timeline').innerText.includes('可见的同步记录')`));
  await evaluate(`document.querySelector('[data-view="files"]').click()`);
  await until(`document.querySelector('[data-folder-offers]') && document.querySelector('#files-results')`);
  assert(await evaluate(`Boolean(document.querySelector('[data-folder-offers]').compareDocumentPosition(document.querySelector('#files-results')) & Node.DOCUMENT_POSITION_FOLLOWING)`));
  assert.equal(await evaluate(`document.querySelectorAll('[aria-label="本机同步文件夹"] .tab').length`),1);
  assert(await evaluate(`document.querySelector('.folder-location').innerText.includes('对方测试设备')`));
  fs.writeFileSync(path.join(stage, 'add-offer'),'');
  await until(`document.querySelector('[data-folder-offers]')?.innerText.includes('新收到的邀请')`);
  assert.equal(await evaluate(`document.querySelectorAll('[aria-label="本机同步文件夹"] .tab').length`),1);
  await until(`document.querySelector('#files-results')?.innerText.includes('example.txt')`);
  await wait(1000);
  await evaluate(`window.stableSearch=document.querySelector('#file-search'); window.listPaints=0; window.listObserver=new MutationObserver(()=>window.listPaints++); window.listObserver.observe(document.querySelector('#files-results'),{childList:true});`);
  let delayed = 0, pendingBrowse = 0, maxBrowse = 0;
  socket.addEventListener('message', event => {
    const message = JSON.parse(event.data);
    if (message.method !== 'Fetch.requestPaused') return;
    delayed++; maxBrowse=Math.max(maxBrowse,++pendingBrowse);
    setTimeout(() => { pendingBrowse--; send('Fetch.continueRequest',{requestId:message.params.requestId}).catch(()=>{}); },1800);
  });
  await send('Fetch.enable',{patterns:[{urlPattern:'*/browse?*',requestStage:'Request'}]});
  fs.writeFileSync(path.join(stage, 'churn'),'');
  await evaluate(`window.fileStorm=setInterval(()=>loadFiles({quiet:true}),150); window.stateStorm=setInterval(()=>refreshState({quiet:true}),150);`);
  await until(`document.querySelector('#files-results')?.innerText.includes('new-directory')`);
  assert(await evaluate(`window.stableSearch===document.querySelector('#file-search')`),'Sync progress replaced the entire files view.');
  assert.equal(maxBrowse,1,'Browse requests overlapped instead of coalescing.');
  assert(await evaluate(`window.listPaints<4`),'Unchanged directory content repainted repeatedly.');
  assert(delayed<=4,'Directory requests multiplied during changes.');
  fs.unlinkSync(path.join(stage, 'churn'));
  await evaluate(`clearInterval(window.fileStorm); clearInterval(window.stateStorm); window.listObserver.disconnect();`);
  await wait(2200);
  await send('Fetch.disable');
  await evaluate(`document.querySelector('[data-action="browse-directory"][data-path="new-directory"]').click()`);
  await until(`document.querySelector('#files-results')?.innerText.includes('new-file.txt')`);
  await until(`!fileLoadPromise`);
  await evaluate(`window.stableList=document.querySelector('#files-results').firstElementChild; loadFiles({quiet:true})`);
  assert(await evaluate(`window.stableList===document.querySelector('#files-results').firstElementChild`),'Identical directory results replaced the list DOM.');
  await evaluate(`document.querySelector('[data-view="overview"]').click()`);
  await until(`document.querySelector('[data-action="pause-sync"]')`);
  assert.equal(await evaluate('document.title'), 'TwinSync');
  assert(!await evaluate(`document.querySelector('.hero').textContent.includes('双机同步')`));
  assert.deepEqual(await evaluate(`[...document.querySelectorAll('.chart strong')].map(node=>node.textContent)`), ['8.00 KB','3 个','1 条']);
  assert.equal(await evaluate(`document.querySelectorAll('.heat i').length`), 42);
  assert.equal(await evaluate(`document.querySelectorAll('.bars i').length`), 14);
  assert.equal(await evaluate(`document.querySelector('.chart-trend polyline').points.numberOfItems`), 7);
  assert(await evaluate(`document.querySelector('.bars .chart-day:last-child').getAttribute('aria-label').includes('发送 2 · 接收 1')`));
  for (const width of [320, 861, 1440]) {
    await send('Emulation.setDeviceMetricsOverride',{width,height:1000,deviceScaleFactor:1,mobile:false});
    assert(await evaluate(`document.documentElement.scrollWidth <= innerWidth && [...document.querySelectorAll('.chart-date')].every(node=>node.scrollWidth<=node.clientWidth)`), 'Overflow at '+width);
  }
  assert(await evaluate(`weeklyCharts(appState.weeklySync.map(day=>({...day,bytes:0,uploaded:0,downloaded:0,slots:Array(6).fill(0)}))).includes('暂无同步记录')`));
  // Wait for the view transition and the resized layout before hit-testing the chart.
  await evaluate(`Promise.allSettled(document.getAnimations().filter(a => a.effect?.getTiming().iterations !== Infinity).map(a=>a.finished)).then(()=>true)`);
  await evaluate('new Promise(resolve=>requestAnimationFrame(()=>requestAnimationFrame(()=>resolve(true))))');
  const point = await evaluate(`(() => {const r=document.querySelector('.bars .chart-day:last-child').getBoundingClientRect();return {x:r.x+r.width/2,y:r.y+20}})()`);
  await send('Input.dispatchMouseEvent',{type:'mouseMoved',...point});
  await until(`getComputedStyle(document.querySelector('.bars .chart-day:last-child'),'::after').content.includes('发送 2')`);
  await evaluate(`document.querySelector('[data-action="pause-sync"]').click()`);
  await until(`appState.settings.syncPaused===true && document.querySelector('[data-action="resume-sync"]')`);
  await wait(800);
  assert(await evaluate(`api('/api/state').then(data=>data.settings.syncPaused===true)`),'Homepage pause did not reach the backend.');
  await checkStopped();
  await evaluate(`document.querySelector('[data-action="resume-sync"]').click()`);
  await until(`appState.settings.syncPaused===false && document.querySelector('[data-action="pause-sync"]')`);
  fs.writeFileSync(path.join(stage, 'settle-overview'),'');
  await until(`document.querySelector('#sync-title')?.textContent.includes('同步完成')`);
  await send('Input.dispatchMouseEvent',{type:'mouseMoved',x:20,y:600});
  await checkDrift();
  assert(await evaluate(`(() => {
    const checking = { ...appState, sync: {state:'syncing',transferActive:false,transferDirection:'upload',done:0} };
    return !transferDirection(checking) && !hasProgress(checking.sync);
  })()`));
  if (process.env.TWINSYNC_CHART_PREVIEW) {
    await wait(450);
    const shot = await send('Page.captureScreenshot',{format:'png'});
    fs.writeFileSync(process.env.TWINSYNC_CHART_PREVIEW,Buffer.from(shot.data,'base64'));
  }
  fs.writeFileSync(path.join(stage, 'start-peer-live'),'');
  await until(`document.querySelector('#sync-title')?.textContent==='对方正在同步'`);
  await until(`document.querySelector('[data-live-file]')?.textContent==='example.txt' && document.querySelector('[data-live-transfer]')?.textContent.includes('接收 512 B')`);
  await checkDirection('download');
  await motion('reduce');
  await until("matchMedia('(prefers-reduced-motion: reduce)').matches");
  await checkStopped();
  await motion('no-preference');
  await send('Emulation.setDeviceMetricsOverride',{width:1440,height:560,deviceScaleFactor:2,mobile:false});
  await evaluate("window.scrollTo({top:document.body.scrollHeight,behavior:'instant'})");
  await until("document.querySelector('#ambient-particles').getBoundingClientRect().bottom < 0");
  await checkStopped();
  await send('Emulation.setDeviceMetricsOverride',{width:1440,height:1000,deviceScaleFactor:1,mobile:false});
  await evaluate("window.scrollTo({top:0,behavior:'instant'})");
  await checkDirection('download');
  fs.writeFileSync(path.join(stage, 'reverse-peer-live'),'');
  await until("document.querySelector('[data-live-transfer]')?.textContent.includes('发送 512 B')");
  await checkDirection('upload');
  fs.writeFileSync(path.join(stage, 'stop-peer-live'),'');
  await until(`document.querySelector('#sync-title')?.textContent.includes('同步完成')`);
  await until(`document.querySelector('.chart:last-child strong')?.textContent==='2 条'`);
  await checkDrift();
  fs.writeFileSync(path.join(stage, 'content', 'example.txt'), 'edit data');
  await until(`document.querySelector('#sync-title')?.textContent==='有文件等待同步'`);
  await until(`document.querySelector('[data-action="sync-now"]:not([disabled])')`);
  await evaluate(`document.querySelector('[data-action="sync-now"]').click()`);
  await until(`document.querySelector('#toast-root')?.innerText.includes('未上线')`);
  assert(await evaluate(`appState.sync.lastResult==='failed' && appState.sync.error.includes('对方测试设备')`),'Offline peer failure did not reach the manual synchronization UI.');
  await checkDrift();
  assert.equal(errors.length,0,JSON.stringify(errors));
  console.log('Real-backend browser regression passed: history recovery, filters, folders, invitations, stable file browsing, responsive charts, tab titles, pause/resume, live sync and directional motion.');
  if(process.env.TWINSYNC_WEB_PREVIEW) { const shot = await send('Page.captureScreenshot',{format:'png'});fs.writeFileSync(process.env.TWINSYNC_WEB_PREVIEW,Buffer.from(shot.data,'base64')); }
  await send('Browser.close');
  // Let Edge release its profile before the PowerShell fixture removes the directory.
  for (let i = 0; i < 50 && browser.exitCode === null; i++) await wait(100);
})().catch(error => {console.error(error);process.exitCode=1;}).finally(() => {if(socket)socket.close();if(browser && browser.exitCode === null)browser.kill();});
