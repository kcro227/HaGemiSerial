// Windows, Node.js 22+. Run the portable FeiyuSerial release with a fresh profile.
import { spawn } from 'node:child_process';
import { once } from 'node:events';
import { mkdtemp, copyFile, readFile, mkdir, writeFile, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { basename, dirname, join, resolve } from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';

const [executable, destination, scene = 'dark-draft'] = process.argv.slice(2);
if (process.platform !== 'win32' || !executable || !destination?.toLowerCase().endsWith('.png') ||
    !['dark-empty', 'dark-draft', 'light-draft'].includes(scene)) {
  console.error('Usage (Windows): node tools/capture-reference.mjs <FeiyuSerial.exe> <candidate.png> [dark-empty|dark-draft|light-draft]');
  process.exit(2);
}

async function waitFor(get, description) {
  const deadline = Date.now() + 30_000;
  while (Date.now() < deadline) {
    const value = await get();
    if (value) return value;
    await sleep(200);
  }
  throw new Error('Timed out waiting for ' + description);
}

const directory = await mkdtemp(join(tmpdir(), 'feiyu-golden-'));
const isolatedExe = join(directory, basename(executable));
let child, socket;
try {
  await copyFile(executable, isolatedExe);
  child = spawn(isolatedExe, [], {
    cwd: directory, stdio: 'ignore', windowsHide: true,
    env: { ...process.env, WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS: '--remote-debugging-port=0' },
  });
  await once(child, 'spawn');
  const devtools = join(directory, 'data', 'webview2', 'EBWebView', 'DevToolsActivePort');
  const port = await waitFor(async () => {
    if (child.exitCode !== null) throw new Error('Reference exited with code ' + child.exitCode);
    return (await readFile(devtools, 'utf8').catch(() => '')).split(/\r?\n/)[0];
  }, 'the isolated WebView2 debug port');
  const page = await waitFor(async () => {
    const response = await fetch('http://127.0.0.1:' + port + '/json/list').catch(() => null);
    if (!response?.ok) return null;
    return (await response.json()).find(p => ['page', 'webview'].includes(p.type) && p.webSocketDebuggerUrl);
  }, 'the application page');
  socket = new WebSocket(page.webSocketDebuggerUrl);
  await once(socket, 'open', { signal: AbortSignal.timeout(10_000) });

  let sequence = 1;
  function call(method, params = {}) {
    const id = sequence++;
    return new Promise((accept, reject) => {
      const controller = new AbortController();
      const timer = setTimeout(() => {
        controller.abort();
        reject(new Error('CDP timeout: ' + method));
      }, 10_000);
      socket.addEventListener('message', event => {
        const reply = JSON.parse(event.data);
        if (reply.id !== id) return;
        clearTimeout(timer);
        controller.abort();
        if (reply.error) reject(new Error(method + ': ' + reply.error.message));
        else accept(reply.result);
      }, { signal: controller.signal });
      socket.send(JSON.stringify({ id, method, params }));
    });
  }
  async function evaluate(expression) {
    const reply = await call('Runtime.evaluate', { expression, awaitPromise: true, returnByValue: true });
    if (reply.exceptionDetails) throw new Error(reply.exceptionDetails.exception?.description ?? reply.exceptionDetails.text);
    return reply.result.value;
  }
  await call('Emulation.setDeviceMetricsOverride', { width: 1280, height: 800, deviceScaleFactor: 1, mobile: false });
  const fixture = JSON.parse(await readFile(new URL('../docs/golden/ports.json', import.meta.url), 'utf8'));
  await call('Page.enable');
  await waitFor(() => evaluate("document.querySelector('.tb-ver')?.textContent === 'v1.15.14'"), 'the release page');
  // The release normally removes its own UI test hooks. On this temporary
  // profile, retain the reference's port-list render hook for the replay.
  await call('Page.addScriptToEvaluateOnNewDocument', { source: 'window.__FEIYU_TEST_HOOKS__ = true' });
  await call('Page.reload');
  await waitFor(() => evaluate(`typeof window.__feiyuTestPorts === 'function' &&
    document.querySelector('.tb-ver')?.textContent === 'v1.15.14' &&
    !!document.querySelector('.editor-body.empty-mode') &&
    !!document.querySelector('.ab-item[data-view="plugin-commands"]') &&
    /^(无|\\d+ 个)$/.test(document.querySelector('#port-meta')?.textContent)`), 'v1.15.14 Chinese UI and port enumeration')
    .catch(async error => {
      const details = await evaluate(`[location.href, typeof window.__feiyuTestPorts, window.__FEIYU_TEST_HOOKS__, document.querySelector('.tb-ver')?.textContent, document.querySelector('.editor-body')?.className, document.querySelector('#port-meta')?.textContent, window.__feiyuPageErrors]`);
      throw new Error(error.message + ' ' + JSON.stringify(details));
    });
  await evaluate('window.__feiyuTestPorts(' + JSON.stringify(fixture) + ')');
  if (scene.endsWith('draft')) {
    await evaluate("document.querySelector('[data-act=\"new-conn\"]').click()");
    await waitFor(() => evaluate("!!document.querySelector('#draft-pane:not(.hidden)')"), 'the draft');
  }
  if (scene === 'light-draft') await evaluate("document.querySelector('#btn-theme').click()");
  await evaluate('document.fonts.ready.then(() => true)');
  await call('Input.dispatchMouseEvent', { type: 'mouseMoved', x: 1150, y: 690 });
  await sleep(800);
  const runtime = await call('Browser.getVersion');
  const state = await evaluate(`({
    size: [innerWidth, innerHeight, devicePixelRatio], lang: document.documentElement.lang,
    port: document.querySelector('#port-select').selectedOptions[0]?.textContent,
    activities: [...document.querySelectorAll('.ab-item')].map(el => el.getAttribute('data-view')),
    summary: document.querySelector('#draft-summary').textContent,
    background: getComputedStyle(document.body).backgroundColor
  })`);
  if (state.port !== fixture[0].label || state.lang !== 'zh-CN' || state.size.join(',') !== '1280,800,1') {
    throw new Error('Unexpected screenshot state: ' + JSON.stringify(state));
  }
  const expectedBackground = scene === 'light-draft' ? 'rgb(255, 255, 255)' : 'rgb(30, 30, 30)';
  if (state.background !== expectedBackground) throw new Error('Unexpected theme: ' + state.background);
  const { data } = await call('Page.captureScreenshot', { format: 'png', fromSurface: true });
  const png = Buffer.from(data, 'base64');
  if (png.readUInt32BE(16) !== 1280 || png.readUInt32BE(20) !== 800) throw new Error('Unexpected captured size');
  await mkdir(dirname(resolve(destination)), { recursive: true });
  await writeFile(destination, png);
  console.log(JSON.stringify({ output: resolve(destination), scene, runtime: runtime.product, ...state }, null, 2));
} finally {
  socket?.close();
  if (child?.pid && child.exitCode === null) {
    const closed = once(child, 'close');
    child.kill();
    await closed;
  }
  // Only this invocation's newly allocated directory is removed.
  await rm(directory, { force: true, recursive: true, maxRetries: 12, retryDelay: 200 });
}
