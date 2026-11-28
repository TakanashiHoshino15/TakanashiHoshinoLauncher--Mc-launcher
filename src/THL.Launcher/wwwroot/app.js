// THL 前端只展示状态并发送请求；安装、微软令牌和文件校验均由 C# 服务执行。
// 学习时可从 api() 的 fetch/await 开始，再对照 Program.cs 的 MapGet/MapPost。
const paths = [
  ['accounts','账户','user'], ['launch','启动','play'], ['rooms','联机','network'],
  ['versions','版本下载','download'],
  ['resources','资源','spark'], ['personalize','个性化','palette'], ['settings','设置','settings']
];
const icons = {
  layers:'<path d="m12 2 9 5-9 5-9-5 9-5Z"/><path d="m3 12 9 5 9-5M3 17l9 5 9-5"/>',
  spark:'<path d="m12 3 1.9 6.1L20 11l-6.1 1.9L12 19l-1.9-6.1L4 11l6.1-1.9L12 3ZM19 19l.6 1.4L21 21l-1.4.6L19 23l-.6-1.4L17 21l1.4-.6L19 19Z"/>',
  user:'<circle cx="12" cy="8" r="4"/><path d="M4 21c0-4 3.6-7 8-7s8 3 8 7"/>',
  settings:'<circle cx="12" cy="12" r="3"/><path d="M19.4 15a1.7 1.7 0 0 0 .3 1.9l.1.1-2.8 2.8-.1-.1a1.7 1.7 0 0 0-1.9-.3 1.7 1.7 0 0 0-1 1.6v.2h-4V21a1.7 1.7 0 0 0-1-1.6 1.7 1.7 0 0 0-1.9.3l-.1.1-2.8-2.8.1-.1a1.7 1.7 0 0 0 .3-1.9 1.7 1.7 0 0 0-1.6-1H3v-4h.2a1.7 1.7 0 0 0 1.6-1 1.7 1.7 0 0 0-.3-1.9l-.1-.1 2.8-2.8.1.1a1.7 1.7 0 0 0 1.9.3 1.7 1.7 0 0 0 1-1.6V3h4v.2a1.7 1.7 0 0 0 1 1.6 1.7 1.7 0 0 0 1.9-.3l.1-.1 2.8 2.8-.1.1a1.7 1.7 0 0 0-.3 1.9 1.7 1.7 0 0 0 1.6 1h.2v4H21a1.7 1.7 0 0 0-1.6 1Z"/>',
  arrow:'<path d="M5 12h14m-6-6 6 6-6 6"/>',
  download:'<path d="M12 3v12m-4-4 4 4 4-4M4 17v4h16v-4"/>',
  network:'<rect x="2.5" y="4" width="7" height="7" rx="1.5"/><rect x="14.5" y="13" width="7" height="7" rx="1.5"/><path d="M9.5 7.5h4a3 3 0 0 1 3 3V13m-9-2v2a3 3 0 0 0 3 3h4"/>',
  play:'<path d="m7 4 13 8-13 8V4Z"/>',
  palette:'<path d="M12 3a9 9 0 1 0 0 18h1.2a2.1 2.1 0 0 0 1.5-3.6 1.4 1.4 0 0 1 1-2.4H18a3 3 0 0 0 3-3A9 9 0 0 0 12 3Z"/><circle cx="7" cy="12" r=".7"/><circle cx="9" cy="8" r=".7"/><circle cx="14" cy="7" r=".7"/><circle cx="17" cy="11" r=".7"/>',
  info:'<circle cx="12" cy="12" r="9"/><path d="M12 11v6m0-10h.01"/>'
};
const $ = selector => document.querySelector(selector);
const escapeHtml = value => String(value ?? '').replace(/[&<>"']/g, c =>
  ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
function safeHttps(value) {
  try { const url = new URL(value); return url.protocol === 'https:' ? url.href : ''; }
  catch { return ''; }
}
function icon(name) {
  return `<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9"
    stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">${icons[name]}</svg>`;
}

let current = 'launch', versions = [], versionPage = 1, category = 'mod';
let versionCategory = 'release', versionMajor = '';
let instances = [], downloads = [], microsoftAccounts = [], offlineAccounts = [], launches = [], modpackJobs = [];
let selectedInstance = localStorage.getItem('thl-instance') || '';
let selectedAccount = localStorage.getItem('thl-account') || '';
let selectedOfflineAccount = localStorage.getItem('thl-offline-account') || '';
let officialLaunch = localStorage.getItem('thl-official-launch') !== 'false';
let launchActionBusy = false;
// 只自动弹出本次界面亲自提交的失败任务；旧任务仍可从启动页手动查看，避免重开时弹旧错误。
const watchedLaunchJobs = new Set(), shownLaunchErrors = new Set();
// 启动接口只有“准备完毕并创建 Java 进程”这一确定里程碑，未提供游戏画面加载百分比。
// 因此准备阶段显示不定量进度；进程创建成功才填满进度条，绝不靠定时器伪造百分比。
let launchProgress = null, launchProgressTimer = null;
let settings = {memoryMb:2048, windowWidth:1280, windowHeight:720,
  theme:'blue'};
let gameDirectory = {mode:'automatic', gameRoot:'', automaticRoot:'', selectedRoot:'', restartRequired:false};
let skinInfo = null, avatarDataUrl = '';
let pendingLoaders = {};
try { pendingLoaders = JSON.parse(localStorage.getItem('thl-pending-loaders') || '{}'); }
catch { pendingLoaders = {}; }
const loaderBusy = new Set();
let toastTimer, deviceTimer, liveBusy = false, resourceSearchSerial = 0, resourceDetailSerial = 0;
const versionPageSize = 24;
const resourceKinds = {mod:'模组', shader:'光影', modpack:'整合包', resourcepack:'材质包'};
const loaderNames = {vanilla:'原版', fabric:'Fabric', forge:'Forge', neoforge:'NeoForge', quilt:'Quilt'};
const versionCategoryNames = {all:'全部', release:'正式版', snapshot:'快照版',
  april:'愚人节版', history:'历史版本', other:'其他版本'};
const themes = [
  ['glass','深色玻璃'],['blue','牛奶蓝'],['pink','牛奶粉'],['yellow','牛奶黄'],
  ['green','牛奶绿'],['purple','牛奶紫'],['orange','牛奶橙'],['hoshino','小鸟游星野主题']
];

function toast(message) {
  const element = $('#toast');
  element.textContent = message;
  element.classList.add('show');
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => element.classList.remove('show'), 5200);
}
async function api(path, options = {}) {
  // fetch 的 Promise 让 UI 在等待下载或授权时仍能响应；错误消息由服务端提供。
  const response = await fetch('/api' + path, {
    ...options, cache:'no-store',
    headers:{'Content-Type':'application/json', ...(options.headers || {})}
  });
  let data = null;
  try { data = await response.json(); } catch {}
  if (!response.ok) throw Error(data?.error || data?.detail || `请求失败 (${response.status})`);
  return data;
}
async function showLaunchError(message, jobId) {
  // 启动前检查错误没有 Java 日志；Java 已启动后退出的详细日志由 C# 服务保存并按任务读取。
  // 使用 textContent 放入游戏日志，避免模组输出的 HTML 被浏览器执行。
  const dialog = document.createElement('dialog');
  dialog.className = 'install-dialog launch-error-dialog glass';
  dialog.setAttribute('aria-labelledby', 'launch-error-title');
  dialog.innerHTML = `<h2 id="launch-error-title">启动错误</h2>
    <p class="launch-error-summary"></p><p class="launch-error-path"></p>
    <pre class="launch-error-log"></pre>
    <div class="dialog-actions"><button type="button" class="btn secondary launch-error-copy" disabled>复制日志</button>
    <button type="button" class="btn primary launch-error-close">关闭</button></div>`;
  document.body.append(dialog);
  dialog.addEventListener('close', () => dialog.remove());
  dialog.querySelector('.launch-error-summary').textContent = message || '游戏启动失败。';
  dialog.querySelector('.launch-error-close').addEventListener('click', () => dialog.close());
  const output = dialog.querySelector('.launch-error-log');
  output.textContent = jobId ? '正在读取本次启动日志…' :
    '启动前检查未通过，Java 进程尚未创建，因此没有游戏进程日志。';
  dialog.showModal();
  if (!jobId) return;
  try {
    const log = await api(`/launches/${encodeURIComponent(jobId)}/log`);
    if (!dialog.isConnected) return;
    dialog.querySelector('.launch-error-path').textContent = `日志文件：${log.path}`;
    output.textContent = log.text || '日志文件为空；请根据上方错误信息检查游戏文件。';
    const copy = dialog.querySelector('.launch-error-copy');
    copy.disabled = !log.text;
    copy.addEventListener('click', async () => {
      try { await navigator.clipboard.writeText(log.text); toast('错误日志已复制。'); }
      catch { toast('复制失败；可在上方选择日志文本，或按显示路径打开文件。'); }
    });
  } catch (error) {
    if (dialog.isConnected) output.textContent = `读取错误日志失败：${error.message}`;
  }
}
async function refreshServiceStatus() {
  // 显示健康检查的真实结果，避免服务退出后侧栏仍声称运行正常。
  try {
    const response = await fetch('/api/status', {cache:'no-store', signal:AbortSignal.timeout(3000)});
    const status = response.ok ? await response.json() : null;
    if (status?.name !== 'THL' || !status.online) throw Error('本地服务未响应');
    $('#service-status').textContent = '本地服务运行中';
    $('#service-dot').classList.remove('disconnected');
  } catch {
    $('#service-status').textContent = '服务已断开，请重启';
    $('#service-dot').classList.add('disconnected');
  }
}
function nav() {
  $('#nav').innerHTML = paths.map(([key, title, picture]) =>
    `<button class="nav-item ${key === current ? 'active' : ''}" data-page="${key}"
       aria-label="${title}" title="${title}"
       aria-current="${key === current ? 'page' : 'false'}">${icon(picture)}<span class="hoshino-nav-icon hoshino-nav-icon-${key}" aria-hidden="true"></span><span class="nav-label">${title}</span></button>`
  ).join('');
  document.querySelectorAll('[data-page]').forEach(button =>
    button.addEventListener('click', () => go(button.dataset.page)));
}
function empty(title, description) {
  return `<div class="empty">${icon('layers')}<strong>${title}</strong><span>${description}</span></div>`;
}
function go(key) {
  if (!paths.some(item => item[0] === key)) return;
  if (key !== 'accounts') { clearInterval(deviceTimer); deviceTimer = null; }
  current = key;
  nav();
  const page = $('#page');
  page.style.animation = 'none';
  void page.offsetWidth;
  page.style.animation = '';
  render();
  window.scrollTo({top:0, behavior:'smooth'});
}
function render() {
  const page = $('#page');
  if (current === 'launch') {
    page.innerHTML = `<div id="home-launch" class="launch-stage">${empty('正在读取已下载版本','请稍候…')}</div>`;
    refreshLive(true);
  } else if (current === 'rooms') {
    renderRooms(page);
  } else if (current === 'versions') {
    page.innerHTML = `<div class="page-heading"><h1>版本下载</h1><p>游戏开发不易，还请大家多多支持正版MC</p></div>
      <h2 class="section-title">已下载</h2><div id="instance-list" class="stack compact-list">${empty('正在读取实例','请稍候…')}</div>
      <h2 class="section-title">官方版本</h2>
      <div class="segmented version-categories" id="version-categories" aria-label="版本类型"></div>
      <div class="toolbar"><input class="input" id="version-search" placeholder="搜索版本号，例如 1.21"
        aria-label="搜索版本"></div>
      <div class="version-major-list" id="version-majors" aria-label="大版本分组"></div>
      <div class="list-caption" id="version-summary"></div>
      <div id="version-list" class="stack">${empty('正在读取官方清单','请稍候…')}</div>
      <div class="pager" id="version-pagination"></div>`;
    $('#version-search').addEventListener('input', () => {
      // 搜索始终覆盖当前类型的所有大版本，不会被上次点选的 1.20 等分组误限制。
      versionMajor = ''; versionPage = 1; drawVersions();
    });
    loadVersions();
    refreshLive(true);
  } else if (current === 'resources') {
    page.innerHTML = `<div class="page-heading"><h1>资源</h1><p>按游戏版本查找模组、光影、材质包与整合包。</p></div>
      <div class="toolbar"><div class="segmented" id="types">
      ${Object.entries(resourceKinds).map(([kind, name]) =>
        `<button class="segment ${category === kind ? 'active' : ''}" data-kind="${kind}">${name}</button>`).join('')}
      </div></div>
      <form id="resource-form" class="toolbar"><input class="input" id="resource-search"
        placeholder="搜索名称或关键词；留空查看热门项目" aria-label="搜索资源">
      <select class="select" id="resource-instance" aria-label="选择游戏实例"><option value="">读取实例中…</option></select>
      <button class="btn primary">搜索</button></form>
      <p class="quiet-note">模组与整合包需要匹配实例的游戏版本和加载器；光影还需游戏内光影加载器。</p>
      <div id="modpack-jobs" class="stack"></div>
      <div id="resource-list" class="stack">${empty('发现适合你的资源','正在读取热门项目…')}</div>
      <div id="resource-detail"></div>`;
    bindResources();
  } else if (current === 'accounts') {
    page.innerHTML = `<div class="page-heading"><h1>账户</h1><p>正版授权在微软官方页面完成，THL 不收集密码。</p></div>
      <div class="grid two">
      <section class="card glass"><div class="card-icon">${icon('user')}</div><h3>本地离线名称</h3>
      <p>仅保存于此电脑，用来标识本地身份；它不代表正版账号，也不能绕过游戏所有权要求。</p>
      <form id="account-form" class="form form-top"><input class="input" name="name"
        placeholder="3–16 位英文字母、数字或下划线" maxlength="16" required aria-label="玩家名称">
      <button class="btn secondary">保存名称</button></form></section>
      <section class="card glass"><div class="card-icon purple">${icon('user')}</div><h3>微软正版账户</h3>
      <p>先为 THL 配置公共客户端应用 ID，再用微软设备码授权。授权后服务端会验证 Minecraft Java 资格。</p>
      <div id="ms-status" class="inline-status">正在读取授权状态…</div>
      <form id="ms-config-form" class="form form-top"><input class="input" name="clientId"
        placeholder="THL 的 Microsoft 应用客户端 ID" aria-label="微软应用客户端 ID">
      <button class="btn secondary">保存 ID</button></form>
      <button id="ms-login" class="btn primary form-top">开始微软授权</button>
      <div id="device-state"></div></section></div>
      <h2 class="section-title">已验证的微软账户</h2><div id="ms-account-list" class="stack"></div>
      <h2 class="section-title">本地离线名称</h2><div id="account-list" class="stack"></div>`;
    bindAccounts();
  } else if (current === 'personalize') {
    page.innerHTML = `<div class="page-heading"><h1>个性化</h1><p>选择角色预览与启动器玻璃色彩。</p></div>
      <div class="settings-grid"><section class="card glass"><h2>人物皮肤</h2>
      <div id="skin-preview" class="skin-preview"></div>
      <form id="skin-form" class="stack"><label class="field-label">导入 PNG<input class="input" type="file" name="file" accept="image/png" required></label>
      <fieldset class="model-choice"><legend>人物模型</legend><label><input type="radio" name="model" value="steve" checked> 史蒂夫（宽手臂）</label>
      <label><input type="radio" name="model" value="alex"> 艾利克斯（细手臂）</label></fieldset>
      <button class="btn primary">保存到启动器</button></form>
      <p class="quiet-note">本机头像预览不会自动修改游戏内皮肤。完成微软授权后，可明确选择正版账号并提交这张 PNG。</p>
      <div id="official-skin-panel"></div></section>
      <section class="card glass"><h2>启动器皮肤</h2><p class="quiet-note">轻透玻璃与温和的马卡龙颜色。</p>
      <div class="theme-grid" id="theme-grid">${themes.map(([id,name]) =>
        `<button class="theme-option ${settings.theme === id ? 'active' : ''}" data-theme="${id}">
        <span class="theme-dot theme-${id}"></span>${name}</button>`).join('')}</div></section></div>`;
    bindPersonalize();
  } else {
    page.innerHTML = `<div class="page-heading"><h1>启动器设置</h1><p>管理游戏启动所需的基本参数。</p></div>
      <section class="card glass settings-card"><h2>游戏启动</h2><p class="quiet-note">内存与窗口尺寸保存后下次启动生效；早期 Beta/Alpha 的窗口尺寸可能由游戏自身决定。</p>
      <form id="settings-form" class="settings-form"><label class="field-label">最大内存（MB）
      <input class="input" type="number" name="memoryMb" min="512" max="32768" step="256" value="${Number(settings.memoryMb) || 2048}" required></label>
      <label class="field-label">游戏窗口宽度<input class="input" type="number" name="windowWidth" min="640" max="3840"
      value="${Number(settings.windowWidth) || 1280}" required></label>
      <label class="field-label">游戏窗口高度<input class="input" type="number" name="windowHeight" min="480" max="2160"
      value="${Number(settings.windowHeight) || 720}" required></label>
      <button class="btn primary">保存设置</button></form>
      <div class="settings-row"><strong>Java</strong><span>根据游戏版本自动安装和选择</span></div>
      <div class="settings-row"><strong>文件修复</strong><button class="link" data-go="versions">前往版本下载 →</button></div></section>
      <section class="card glass settings-card game-directory-card"><h2>游戏目录</h2>
      <p class="quiet-note">选择游戏下载与启动所用的 .minecraft 文件夹。</p>
      <form id="game-directory-form" class="game-directory-form">
        <label class="game-directory-option"><input type="radio" name="mode" value="automatic" checked>
          <span><strong>自动创建（默认）</strong><small>在启动器所在磁盘的根目录生成 .minecraft</small>
          <em id="automatic-root">正在读取路径…</em></span></label>
        <label class="game-directory-option"><input type="radio" name="mode" value="manual">
          <span><strong>使用已有目录</strong><small>导入电脑上现有的 .minecraft 文件夹</small></span></label>
        <div id="game-directory-manual" class="game-directory-manual" hidden>
          <label class="field-label">已有 .minecraft 文件夹的绝对路径
            <span class="game-directory-picker"><input class="input" type="text" name="gameRoot"
              placeholder="例如 D:\\.minecraft" autocomplete="off" spellcheck="false">
              <button class="btn secondary" type="button" id="pick-game-root">浏览文件夹</button></span></label>
          <p class="quiet-note">请选择 .minecraft 文件夹本身；现有游戏文件不会被移动或删除。</p>
        </div>
        <button class="btn primary" type="submit">保存游戏目录</button>
      </form>
      <div class="settings-row"><strong>当前使用</strong><span id="game-directory-current">正在读取…</span></div>
      <div id="game-directory-restart" class="notice game-directory-restart" hidden></div>
      </section>`;
    bindSettings();
    bindGameDirectory();
  }
  page.querySelectorAll('[data-go]').forEach(button =>
    button.addEventListener('click', () => go(button.dataset.go)));
}

async function refreshLive(showErrors = false) {
  if (liveBusy || (!['launch','versions','resources'].includes(current) &&
      !Object.keys(pendingLoaders).length)) return;
  liveBusy = true;
  try {
    [instances, downloads, microsoftAccounts, offlineAccounts, launches, modpackJobs] = await Promise.all([
      api('/instances'), api('/downloads'), api('/accounts/microsoft'), api('/accounts'),
      api('/launches'), api('/modpacks/jobs')
    ]);
    if (current === 'launch') {
      drawHomeLaunch();
      const failed = launches.find(job => watchedLaunchJobs.has(job.id) &&
        job.state === 'failed' && !shownLaunchErrors.has(job.id));
      if (failed) {
        shownLaunchErrors.add(failed.id);
        void showLaunchError(failed.error, failed.id);
      }
    }
    if (current === 'versions') drawInstances();
    if (current === 'resources') drawModpackJobs();
    processPendingLoaders();
  } catch (error) { if (showErrors) toast(error.message); }
  finally { liveBusy = false; }
}
function savePendingLoaders() {
  localStorage.setItem('thl-pending-loaders', JSON.stringify(pendingLoaders));
}
async function processPendingLoaders() {
  // 原版下载在服务端后台执行；浏览器重新打开后继续完成用户选定的加载器。
  // 只对标记为“已安装”的实例执行，避免把半下载的游戏误当成完整安装。
  for (const [id, value] of Object.entries(pendingLoaders)) {
    const pending = typeof value === 'string' ? {kind:value,version:null} : value;
    const instance = instances.find(item => item.id === id);
    if (!instance || instance.state !== '已安装' || loaderBusy.has(id)) continue;
    loaderBusy.add(id);
    try {
      if (!['fabric','forge','neoforge','quilt'].includes(pending.kind))
        throw Error('未知的模组加载器。');
      let version = pending.version;
      if (!version) {
        const entry = (await api(`/loaders/${encodeURIComponent(instance.version)}`))
          .find(item => item.kind === pending.kind);
        if (!entry?.installable) throw Error(entry?.reason || '此加载器暂不能安装。');
        version = entry.versions.find(item => item.stable)?.version ||
          entry.versions[0]?.version;
      }
      if (!version) throw Error(`${instance.version} 没有可用的 ${loaderNames[pending.kind]} 发布版；原版已安装。`);
      const result = await api(`/instances/${id}/${pending.kind}`, {
        method:'POST', body:JSON.stringify({version})
      });
      delete pendingLoaders[id];
      savePendingLoaders();
      toast(`${loaderNames[pending.kind]} ${result.loaderVersion} 已安装到 ${instance.name}。`);
      instances = await api('/instances');
      if (current === 'versions') drawInstances();
      if (current === 'launch') drawHomeLaunch();
    } catch (error) {
      delete pendingLoaders[id];
      savePendingLoaders();
      toast(error.message);
      if (current === 'versions') drawInstances();
    } finally { loaderBusy.delete(id); }
  }
}
function latestJob(instance) {
  const jobs = downloads.filter(job => job.instanceId === instance.id);
  return jobs.find(job => ['queued','running'].includes(job.state)) ||
    jobs.find(job => job.state === (instance.state === '已安装' ? 'completed' : 'failed')) ||
    jobs[0] || null;
}
function statusTag(instance) {
  return `<span class="tag ${instance.state === '已安装' ? '' : 'muted'}">${escapeHtml(instance.state)}</span>`;
}
function setLaunchProgress(phase, instanceId, jobId = null) {
  clearTimeout(launchProgressTimer);
  launchProgressTimer = null;
  launchProgress = phase ? {phase, instanceId, jobId} : null;
  if (current === 'launch') drawHomeLaunch();
  if (phase === 'started') {
    // 进度完成只表示 Java 进程已创建；提示短暂保留供用户阅读，随后还原简洁启动页。
    launchProgressTimer = setTimeout(() => {
      if (launchProgress?.jobId === jobId) {
        launchProgress = null;
        if (current === 'launch') drawHomeLaunch();
      }
    }, 7000);
  }
}
function launchProgressMarkup(instanceId) {
  if (!launchProgress || launchProgress.instanceId !== instanceId) return '';
  const started = launchProgress.phase === 'started';
  const label = started ? 'Java 进程已启动，游戏画面可能仍在加载' :
    '正在核对身份和启动所需文件';
  return `<div class="launch-progress ${started ? 'complete' : 'pending'}">
    <div class="launch-progress-track" role="progressbar" aria-label="${label}"
      aria-valuemin="0" aria-valuemax="100" ${started ? 'aria-valuenow="100"' : ''}>
      <span class="launch-progress-fill"></span></div>
    <div class="launch-progress-caption" role="status">${label}</div></div>`;
}
function drawHomeLaunch() {
  const host = $('#home-launch');
  if (!host) return;
  // 整合包先完成原版下载，再装加载器/模组。作业结束前不允许启动中间态实例。
  const packBusy = new Set(modpackJobs.filter(job => ['queued','running'].includes(job.state))
    .map(job => job.instanceId));
  const ready = instances.filter(item => item.state === '已安装' && !packBusy.has(item.id));
  if (!ready.some(item => item.id === selectedInstance)) selectedInstance = ready[0]?.id || '';
  if (!microsoftAccounts.some(item => item.id === selectedAccount))
    selectedAccount = microsoftAccounts[0]?.id || '';
  if (!offlineAccounts.some(item => item.id === selectedOfflineAccount))
    selectedOfflineAccount = offlineAccounts[0]?.id || '';
  const last = launches.find(job => job.instanceId === selectedInstance);
  const selected = ready.find(item => item.id === selectedInstance);
  if (launchProgress?.jobId && last?.id === launchProgress.jobId && last.state !== 'running') {
    clearTimeout(launchProgressTimer);
    launchProgress = null;
  }
  // 正版与离线身份分别选择，切换勾选框时不能把本地名称误当成微软账号。
  // 学习重点：条件表达式与数组 find；两种身份最终走同一个 /api/launch 入口。
  const account = officialLaunch ? microsoftAccounts.find(item => item.id === selectedAccount) :
    offlineAccounts.find(item => item.id === selectedOfflineAccount);
  const lastText = last ? (last.state === 'running' ? '游戏运行中' :
    last.state === 'completed' ? '游戏已退出' :
    `启动失败${last.error ? '：' + last.error : ''}`) : '';
  const hint = !ready.length ? '尚无已下载版本' : !officialLaunch ?
    lastText || (account ? '本地离线名称不能通过正版服务器验证。' :
      '点击启动后设置本地离线名称；可用于本地世界及允许离线身份的服务器。') :
    !account ? '请在“账户”中完成微软授权与 Java 版资格验证。' : lastText;
  host.innerHTML = `<div class="launch-center">
    <div class="skin-avatar ${avatarDataUrl ? 'skin-avatar-custom' : ''}" aria-label="皮肤头像">${avatarMarkup()}</div>
    <div class="launch-name">${escapeHtml(account?.name || (officialLaunch ? '我的世界' : '本地离线玩家'))}</div>
    <button class="btn primary launch-main-button" id="launch-game" ${selected && !launchActionBusy && (!officialLaunch || account) ? '' : 'disabled'}>
      ${icon('play')} 启动游戏</button>
    ${launchProgressMarkup(selectedInstance)}
    <label class="official-choice"><input type="checkbox" id="official-launch" ${officialLaunch ? 'checked' : ''}> 正版启动</label>
    ${!officialLaunch && offlineAccounts.length > 1 ? `<label class="offline-choice">本地离线名称
      <select class="select" id="launch-offline-account" aria-label="选择本地离线名称">
      ${offlineAccounts.map(item => `<option value="${escapeHtml(item.id)}" ${item.id === selectedOfflineAccount ? 'selected' : ''}>${escapeHtml(item.name)}</option>`).join('')}
      </select></label>` : ''}
    ${hint ? `<div class="launch-hint">${escapeHtml(hint)}</div>` : ''}
    ${last?.state === 'failed' ? '<button class="link launch-log-link" id="home-launch-error">查看错误日志</button>' : ''}
    ${officialLaunch && !account ? '<button class="link launch-account-link" id="home-account">前往账户</button>' : ''}
  </div>
  <div class="version-dock glass"><div class="dock-icon">${icon('layers')}</div>
    <label>已下载的版本<select class="select" id="launch-instance" ${ready.length ? '' : 'disabled'}>
      ${ready.length ? ready.map(item => `<option value="${item.id}" ${item.id === selectedInstance ? 'selected' : ''}>
      ${escapeHtml(item.name)} · ${escapeHtml(item.version)}${item.loaderKind ? ` · ${escapeHtml(item.loaderKind)}` : ''}</option>`).join('') :
      '<option>还没有版本</option>'}</select></label>
    <button class="link dock-download" id="home-browse">${ready.length ? '管理版本' : '下载版本'} →</button></div>`;
  $('#launch-instance')?.addEventListener('change', event => {
    selectedInstance = event.target.value;
    localStorage.setItem('thl-instance', selectedInstance);
    drawHomeLaunch();
  });
  $('#official-launch').addEventListener('change', event => {
    officialLaunch = event.target.checked;
    localStorage.setItem('thl-official-launch', String(officialLaunch));
    drawHomeLaunch();
  });
  $('#launch-offline-account')?.addEventListener('change', event => {
    selectedOfflineAccount = event.target.value;
    localStorage.setItem('thl-offline-account', selectedOfflineAccount);
    drawHomeLaunch();
  });
  $('#home-browse').addEventListener('click', () =>
    selected ? showInstanceManagerDialog(selected.id) : go('versions'));
  $('#home-account')?.addEventListener('click', () => go('accounts'));
  $('#home-launch-error')?.addEventListener('click', () => showLaunchError(last.error, last.id));
  $('#launch-game').addEventListener('click', async event => {
    if (!selectedInstance || launchActionBusy || (officialLaunch && !selectedAccount)) return;
    const launchInstanceId = selectedInstance;
    launchActionBusy = true;
    event.currentTarget.disabled = true;
    try {
      // 第一次离线启动时在这里创建本地名称，用户无须先完成微软授权。
      // 服务端仍会分别校验账户类型，并校验游戏文件后才启动 Java 进程。
      let accountId = officialLaunch ? selectedAccount : selectedOfflineAccount;
      if (!officialLaunch && !accountId) accountId = await askOfflineName();
      if (!accountId) return;
      setLaunchProgress('preparing', launchInstanceId);
      const job = await api('/launch', {method:'POST', body:JSON.stringify({
        instanceId:launchInstanceId, accountId, officialLaunch
      })});
      watchedLaunchJobs.add(job.id);
      setLaunchProgress('started', launchInstanceId, job.id);
      toast('已提交启动请求，正在观察 Java 进程。');
      await refreshLive(true);
    } catch (error) { setLaunchProgress(null); await showLaunchError(error.message, null); }
    finally { launchActionBusy = false; if (current === 'launch') drawHomeLaunch(); }
  });
}
function askOfflineName() {
  // Promise 把对话框的异步提交变成一个可 await 的账户 ID；取消时返回 null。
  // 学习重点：Promise、表单 submit 事件和 async/await，可对照 bindAccounts()。
  return new Promise(resolve => {
    const dialog = document.createElement('dialog');
    dialog.className = 'install-dialog glass';
    dialog.innerHTML = `<h2 id="offline-name-title">设置本地离线名称</h2>
      <p>名称只保存在此电脑。离线身份不能通过正版服务器验证。</p>
      <form id="offline-name-form" class="stack"><label class="field-label">玩家名称
        <input class="input" name="name" maxlength="16" pattern="[A-Za-z0-9_]{3,16}"
          placeholder="3–16 位英文字母、数字或下划线" required autocomplete="off"></label>
        <div class="dialog-actions"><button type="button" class="btn secondary" id="offline-name-cancel">取消</button>
          <button type="submit" class="btn primary">保存并启动</button></div></form>`;
    dialog.setAttribute('aria-labelledby', 'offline-name-title');
    document.body.append(dialog);
    dialog.addEventListener('close', () => { const id = dialog.returnValue || null; dialog.remove(); resolve(id); }, {once:true});
    dialog.querySelector('#offline-name-cancel').addEventListener('click', () => dialog.close());
    dialog.querySelector('#offline-name-form').addEventListener('submit', async event => {
      event.preventDefault();
      const button = event.currentTarget.querySelector('button[type="submit"]');
      button.disabled = true;
      try {
        const name = event.currentTarget.elements.name.value.trim();
        const account = await api('/accounts/offline', {method:'POST', body:JSON.stringify({name})});
        offlineAccounts.push(account);
        selectedOfflineAccount = account.id;
        localStorage.setItem('thl-offline-account', account.id);
        dialog.close(account.id);
      } catch (error) { toast(error.message); button.disabled = false; }
    });
    dialog.showModal();
    dialog.querySelector('input[name="name"]').focus();
  });
}
function drawInstances() {
  const host = $('#instance-list');
  if (!host) return;
  host.innerHTML = instances.length ? instances.map(instance => {
    const job = latestJob(instance);
    const packRecord = modpackJobs.find(item => item.instanceId === instance.id);
    const packJob = packRecord && ['queued','running'].includes(packRecord.state) ? packRecord : null;
    const active = Boolean(packJob || job && ['queued','running'].includes(job.state));
    const progress = job?.total > 0 ? Math.min(100, Math.round(job.completed / job.total * 100)) : 0;
    const detail = packJob ? packJob.stage : packRecord?.state === 'failed' ?
      `整合包安装失败：${packRecord.error || '前往资源页重新创建安装。'}` : active ? `${job.stage} · ${job.completed}/${job.total}` :
      pendingLoaders[instance.id] ? `原版完成后自动安装 ${loaderNames[(typeof pendingLoaders[instance.id] === 'string' ? pendingLoaders[instance.id] : pendingLoaders[instance.id].kind)] || '加载器'}` :
      instance.state === '已安装' ? '游戏文件已安装；可校验修复。' :
      job?.state === 'failed' ? `安装失败：${job.error || '请重试'}` :
      '尚未完成安装，可重试。';
    // 旧 Alpha/Beta/rd 不显示通用加载器入口；是否真正兼容由官方目录决定。
    const oldGame = /^(?:[ab]\d|rd-|inf-|c\d)/i.test(instance.version);
    const canShowLoader = instance.state === '已安装' && !active && !pendingLoaders[instance.id] &&
      ((!instance.loaderKind && !oldGame) ||
        ['fabric','quilt','forge','neoforge'].includes(instance.loaderKind));
    return `<div class="row glass instance-row"><div class="row-main"><strong>${escapeHtml(instance.name)}
      <span class="mini">· ${escapeHtml(instance.version)}${instance.loaderKind ?
        ` · ${escapeHtml(instance.loaderKind)} ${escapeHtml(instance.loaderVersion)}` : ''}</span></strong>
      <small title="${escapeHtml(detail)}">${escapeHtml(detail)}</small>
      ${active ? `<div class="progress"><span style="width:${progress}%"></span></div>` : ''}</div>
      <div class="row-right">${packJob ? '<span class="tag muted">整合包安装中</span>' : statusTag(instance)}
      ${instance.state === '已安装' ? `<button class="btn secondary manage-instance" data-id="${instance.id}">管理</button>` : ''}
      ${canShowLoader ? `<button class="btn secondary loader-install" data-id="${instance.id}">
      ${instance.loaderKind ? `重装 ${loaderNames[instance.loaderKind]}` : '选择加载器'}</button>` : ''}
      ${packRecord?.state === 'failed' ? '<button class="btn secondary view-pack-jobs">查看整合包任务</button>' :
      `<button class="btn secondary retry-install" data-id="${instance.id}" ${active ? 'disabled' : ''}>
      ${instance.state === '已安装' ? '校验／修复' : '重试安装'}</button>`}</div></div>`;
  }).join('') : empty('还没有游戏实例','在上方选一个官方版本开始安装。');
  host.querySelectorAll('.retry-install').forEach(button =>
    button.addEventListener('click', async () => {
      button.disabled = true;
      try {
        await api(`/instances/${button.dataset.id}/retry`, {method:'POST'});
        toast('已开始校验和修复；进度会持续更新。');
        await refreshLive(true);
      } catch (error) { toast(error.message); button.disabled = false; }
    }));
  host.querySelectorAll('.loader-install').forEach(button =>
    button.addEventListener('click', () => showInstanceLoaderDialog(button.dataset.id)));
  host.querySelectorAll('.manage-instance').forEach(button =>
    button.addEventListener('click', () => showInstanceManagerDialog(button.dataset.id)));
  host.querySelectorAll('.view-pack-jobs').forEach(button =>
    button.addEventListener('click', () => go('resources')));
}
async function showInstanceManagerDialog(instanceId) {
  // 管理页只把实例 ID 交给 C#；后端从 AppStore 核对 ID 并计算目录，网页不传本机路径。
  // 学习重点：async/await 获取真实文件列表、数组 map 渲染，以及 escapeHtml 防止文件名被解释成 HTML。
  const dialog = document.createElement('dialog');
  dialog.className = 'install-dialog instance-manager-dialog glass';
  dialog.innerHTML = `<h2>管理版本</h2><div class="notice">正在读取此实例的文件…</div>
    <div class="dialog-actions"><button type="button" class="btn secondary manager-close">关闭</button></div>`;
  document.body.append(dialog);
  dialog.addEventListener('close', () => dialog.remove(), {once:true});
  dialog.querySelector('.manager-close').addEventListener('click', () => dialog.close());
  dialog.showModal();
  try {
    const details = await api(`/instances/${encodeURIComponent(instanceId)}/contents`);
    if (!dialog.isConnected) return;
    const sections = [
      ['mods', '模组', 'mods'], ['shaderpacks', '光影', 'shaderpacks'],
      ['resourcepacks', '材质包', 'resourcepacks']
    ];
    const files = sections.map(([key, title, folder]) => {
      const entries = details[key] || [];
      return `<section class="manager-section"><h3>${title}<small>${entries.length}</small></h3>
        <div class="manager-files">${entries.length ? entries.map(file =>
          `<div class="manager-file" title="${escapeHtml(file.relativePath)}">
            <span>${escapeHtml(file.name)}</span><small>${file.isDirectory ? '文件夹' :
              `${(Number(file.sizeBytes) / 1024 / 1024).toFixed(1)} MB`}</small></div>`
        ).join('') : `<p>尚无${title}文件</p>`}</div>
        <small class="manager-folder">${escapeHtml(folder)} /</small></section>`;
    }).join('');
    const modAllowed = ['fabric','forge','neoforge','quilt'].includes(details.loaderKind) &&
      !details.hasModpack;
    const notice = details.hasModpack ? '此整合包由固定依赖清单管理，当前不支持在启动器内混装模组。' :
      !details.loaderKind ? '原版实例需要先安装 Fabric、Forge、NeoForge 或 Quilt 加载器才能添加模组。' :
      '模组会按游戏版本和加载器筛选，下载到此实例的 mods 文件夹。';
    dialog.innerHTML = `<h2>${escapeHtml(details.name)}</h2>
      <p class="manager-meta">Minecraft ${escapeHtml(details.version)} · ${escapeHtml(loaderNames[details.loaderKind] || '原版')}${details.loaderVersion ?
        ` ${escapeHtml(details.loaderVersion)}` : ''}</p>
      <p class="manager-path" title="${escapeHtml(details.gameDirectory)}">实例文件夹：${escapeHtml(details.gameDirectory)}</p>
      <p class="quiet-note">这里显示目录中的文件；光影和材质包是否启用仍以游戏内设置为准。</p>
      <div class="manager-sections">${files}</div>
      <div class="notice">${notice}</div>
      <div class="dialog-actions">
        ${!details.loaderKind && !details.hasModpack ? '<button type="button" class="btn secondary manager-loader">安装加载器</button>' : ''}
        <button type="button" class="btn secondary manager-close">关闭</button>
        <button type="button" class="btn primary manager-add-mod" ${modAllowed ? '' : 'disabled'}>添加模组</button>
      </div>`;
    dialog.querySelector('.manager-close').addEventListener('click', () => dialog.close());
    dialog.querySelector('.manager-loader')?.addEventListener('click', () => {
      dialog.close();
      showInstanceLoaderDialog(details.instanceId);
    });
    dialog.querySelector('.manager-add-mod').addEventListener('click', () => {
      // 复用资源页已有的版本/加载器过滤与安装接口；安装器写入同一实例的 mods。
      category = 'mod';
      selectedInstance = details.instanceId;
      localStorage.setItem('thl-instance', selectedInstance);
      dialog.close();
      go('resources');
    });
  } catch (error) {
    if (!dialog.isConnected) return;
    dialog.querySelector('.notice').textContent = `读取失败：${error.message}`;
  }
}
async function showInstanceLoaderDialog(instanceId) {
  const instance = instances.find(item => item.id === instanceId);
  if (!instance) return;
  const dialog = document.createElement('dialog');
  dialog.className = 'install-dialog loader-dialog glass';
  dialog.innerHTML = `<h2>${escapeHtml(instance.name)} · 加载器</h2>
    <p>选择与 ${escapeHtml(instance.version)} 兼容的官方加载器发布版。</p>
    <div id="instance-loader-choice">正在读取兼容版本…</div>
    <div class="dialog-actions"><button type="button" class="btn secondary loader-cancel">关闭</button>
    <button type="button" class="btn primary loader-confirm" disabled>下载并安装</button></div>`;
  document.body.append(dialog);
  dialog.addEventListener('close', () => dialog.remove());
  dialog.querySelector('.loader-cancel').addEventListener('click', () => dialog.close());
  dialog.showModal();
  try {
    const catalog = await api(`/loaders/${encodeURIComponent(instance.version)}`);
    if (!dialog.isConnected) return;
    // 已有加载器的实例只允许重装同类；原版实例可选所有已接通的类型。
    const choices = catalog.filter(item => item.kind !== 'vanilla' && item.installable &&
      item.versions?.length && (!instance.loaderKind || item.kind === instance.loaderKind));
    const host = dialog.querySelector('#instance-loader-choice');
    host.innerHTML = choices.length ? `<label class="field-label">加载器
      <select class="select" id="existing-loader-kind">${choices.map(item =>
        `<option value="${escapeHtml(item.kind)}">${escapeHtml(item.name)}</option>`).join('')}</select></label>
      <div id="existing-loader-versions"></div>` :
      '<div class="notice">官方目录没有适配此游戏版本且已接通安装的加载器。</div>';
    function showVersions() {
      const kind = dialog.querySelector('#existing-loader-kind')?.value;
      const releases = choices.find(item => item.kind === kind)?.versions || [];
      const stable = releases.find(item => item.stable) || releases[0];
      dialog.querySelector('#existing-loader-versions').innerHTML =
        `<label class="field-label">${loaderNames[kind]} 版本<select class="select" id="existing-loader-version">
        ${releases.map(item => `<option value="${escapeHtml(item.version)}"
          ${item.version === stable?.version ? 'selected' : ''}>${escapeHtml(item.version)}${item.stable ? ' · 稳定版' : ''}</option>`).join('')}
        </select></label>`;
    }
    if (choices.length) {
      showVersions();
      dialog.querySelector('#existing-loader-kind').addEventListener('change', showVersions);
    }
    const confirm = dialog.querySelector('.loader-confirm');
    confirm.disabled = !choices.length;
    confirm.addEventListener('click', async () => {
      confirm.disabled = true;
      confirm.textContent = '下载与校验中…';
      try {
        const kind = dialog.querySelector('#existing-loader-kind').value;
        const version = dialog.querySelector('#existing-loader-version').value;
        const result = await api(`/instances/${instanceId}/${kind}`, {
          method:'POST', body:JSON.stringify({version})
        });
        dialog.close();
        toast(`${loaderNames[kind]} ${result.loaderVersion} 已安装。`);
        await refreshLive(true);
      } catch (error) { toast(error.message); confirm.disabled = false; confirm.textContent = '重试安装'; }
    });
  } catch (error) {
    if (dialog.isConnected) dialog.querySelector('#instance-loader-choice').innerHTML =
      `<div class="notice">${escapeHtml(error.message)}</div>`;
  }
}
async function loadVersions() {
  try {
    versions = await api('/versions');
    if (current === 'versions') drawVersions();
  } catch (error) {
    if (current === 'versions') $('#version-list').innerHTML =
      empty('官方清单暂不可用', escapeHtml(error.message));
    toast(error.message);
  }
}
// 官方清单只给 release/snapshot/old_beta/old_alpha，不会单独标记愚人节版。
// 因此只把核实过的特殊 ID 从 snapshot 中分出，不猜测普通 4 月快照的性质。
// 学习重点：Set 适合做固定集合的成员判断；以后官方新增特别版可在这里补充。
const aprilFoolsIds = new Set([
  '15w14a','1.rv-pre1','3d shareware v1.34','20w14infinite',
  '22w13oneblockatatime','23w13a_or_b','24w14potato',
  '25w14craftmine','26w14a'
]);
function versionSection(version) {
  if (version.type === 'release') return 'release';
  if (version.type === 'snapshot')
    return aprilFoolsIds.has(version.id.toLowerCase()) ? 'april' : 'snapshot';
  if (version.type === 'old_beta' || version.type === 'old_alpha') return 'history';
  return 'other';
}
function versionMajorGroup(version, section) {
  const id = version.id.toLowerCase();
  if (section === 'april') return `${new Date(version.releaseTime).getUTCFullYear()} 年`;
  if (section === 'history') {
    const stage = version.type === 'old_beta' ? 'Beta' : 'Alpha';
    const numbered = id.match(/^[ab](\d+\.\d+)/);
    if (numbered) return `${stage} ${numbered[1]}`;
    if (id.startsWith('rd-')) return 'Pre-Classic';
    if (id.startsWith('c')) return 'Classic';
    if (id.startsWith('inf-')) return 'Infdev';
    if (id.startsWith('in-')) return 'Indev';
    return '其他历史版本';
  }
  // 正式版以及新式 26.4-snapshot-1 直接带有大版本号。
  const numbered = id.match(/^(\d+\.\d+)(?=\.|-|_|$)/);
  if (numbered) return numbered[1];
  // 旧式 23w31a 没有官方目标版本字段；按年份分组避免猜错它属于哪次正式更新。
  const weekly = id.match(/^(\d{2})w\d{2}/);
  if (weekly) return `20${weekly[1]} 年`;
  const year = new Date(version.releaseTime).getUTCFullYear();
  return Number.isFinite(year) ? `${year} 年` : '其他版本';
}
function drawVersions() {
  if (current !== 'versions') return;
  const query = $('#version-search').value.trim().toLowerCase();
  const counts = {all:versions.length, release:0, snapshot:0, april:0, history:0, other:0};
  versions.forEach(version => counts[versionSection(version)]++);
  const sections = ['release','snapshot','april','history','all'];
  if (counts.other) sections.push('other');
  $('#version-categories').innerHTML = sections.map(section =>
    `<button class="segment ${versionCategory === section ? 'active' : ''}" type="button"
      data-version-section="${section}" aria-pressed="${versionCategory === section}">
      ${versionCategoryNames[section]} <span class="version-count">${counts[section]}</span></button>`).join('');
  $('#version-categories').querySelectorAll('[data-version-section]').forEach(button =>
    button.addEventListener('click', () => {
      versionCategory = button.dataset.versionSection;
      versionMajor = ''; versionPage = 1; drawVersions();
    }));

  // Map 把每个大版本的数量和最近发布日期合并，目录仍保留官方返回的所有条目。
  // 学习重点：filter 先按类型与搜索词筛选，Map 再汇总，分页只作用于显示结果。
  const matching = versions.filter(version =>
    (versionCategory === 'all' || versionSection(version) === versionCategory) &&
    version.id.toLowerCase().includes(query));
  const groups = new Map();
  const grouped = matching.map(version => {
    const major = versionMajorGroup(version, versionSection(version));
    const previous = groups.get(major) || {label:major, count:0, newest:0};
    previous.count++;
    previous.newest = Math.max(previous.newest, Date.parse(version.releaseTime) || 0);
    groups.set(major, previous);
    return {version, major};
  });
  if (versionMajor && !groups.has(versionMajor)) versionMajor = '';
  const orderedGroups = [...groups.values()].sort((a,b) =>
    b.newest - a.newest || b.label.localeCompare(a.label, 'zh-CN', {numeric:true}));
  $('#version-majors').innerHTML = orderedGroups.length ?
    `<button class="version-major ${versionMajor === '' ? 'active' : ''}" type="button"
      data-version-major="" aria-pressed="${versionMajor === ''}">全部大版本 <small>${matching.length}</small></button>` +
    orderedGroups.map(group =>
      `<button class="version-major ${versionMajor === group.label ? 'active' : ''}" type="button"
        data-version-major="${escapeHtml(group.label)}" aria-pressed="${versionMajor === group.label}">
        ${escapeHtml(group.label)} <small>${group.count}</small></button>`).join('') : '';
  $('#version-majors').querySelectorAll('[data-version-major]').forEach(button =>
    button.addEventListener('click', () => {
      versionMajor = button.dataset.versionMajor;
      versionPage = 1; drawVersions();
    }));

  const filtered = versionMajor ? grouped.filter(item => item.major === versionMajor) : grouped;
  const pages = Math.max(1, Math.ceil(filtered.length / versionPageSize));
  versionPage = Math.min(versionPage, pages);
  const first = (versionPage - 1) * versionPageSize;
  const shown = filtered.slice(first, first + versionPageSize);
  $('#version-summary').textContent = `${versionCategoryNames[versionCategory]} · ${versionMajor || '全部大版本'} · ` +
    `共 ${filtered.length} 个匹配版本 · 第 ${versionPage}/${pages} 页`;
  $('#version-list').innerHTML = shown.length ? shown.map(({version, major}) =>
    `<div class="row glass"><div class="row-main"><strong>${escapeHtml(version.id)}</strong>
    <small>${new Date(version.releaseTime).toLocaleDateString('zh-CN')} · ${escapeHtml(major)} · 官方清单</small></div>
    <div class="row-right"><span class="tag ${versionSection(version) === 'release' ? '' : 'muted'}">
    ${versionCategoryNames[versionSection(version)] || escapeHtml(version.type)}</span>
    <button class="btn secondary install" data-version="${escapeHtml(version.id)}">安装</button></div></div>`
  ).join('') : empty('没有匹配的版本','试试其他版本号或类型。');
  $('#version-list').querySelectorAll('.install').forEach(button =>
    button.addEventListener('click', () => showInstallDialog(button.dataset.version)));
  $('#version-pagination').innerHTML = filtered.length ? `<button class="btn secondary" id="prev-version"
    ${versionPage === 1 ? 'disabled' : ''}>上一页</button><span>${versionPage} / ${pages}</span>
    <button class="btn secondary" id="next-version" ${versionPage === pages ? 'disabled' : ''}>下一页</button>` : '';
  $('#prev-version')?.addEventListener('click', () => { versionPage--; drawVersions(); });
  $('#next-version')?.addEventListener('click', () => { versionPage++; drawVersions(); });
}
async function showInstallDialog(version) {
  const dialog = document.createElement('dialog');
  dialog.className = 'install-dialog loader-dialog glass';
  dialog.innerHTML = `<form id="install-form"><h2>${escapeHtml(version)}</h2>
    <label class="field-label">游戏名称<input class="input" name="name" value="${escapeHtml(version)}"
      maxlength="60" required aria-label="游戏名称"></label>
    <fieldset class="loader-options"><legend>加载器</legend><div id="loader-list" class="stack">读取官方目录中…</div></fieldset>
    <div id="loader-versions"></div>
    <div class="dialog-actions"><button type="button" class="btn secondary" id="cancel-install">取消</button>
    <button class="btn primary" disabled>安装</button></div></form>`;
  document.body.append(dialog);
  dialog.addEventListener('close', () => dialog.remove());
  dialog.querySelector('#cancel-install').addEventListener('click', () => dialog.close());
  const form = dialog.querySelector('#install-form');
  let catalog = [];
  function renderLoaderCatalog() {
    const order = ['vanilla','fabric','forge','neoforge','quilt'];
    const byKind = new Map(catalog.map(entry => [entry.kind, entry]));
    dialog.querySelector('#loader-list').innerHTML = order.map(kind => {
      const entry = byKind.get(kind) || {kind,name:loaderNames[kind],
        installable:false,reason:'目录未提供',versions:[]};
      const versions = entry.versions || [];
      const summary = entry.installable ?
        (kind === 'vanilla' ? '官方游戏文件' : `可选择 ${versions.length} 个加载器版本`) :
        `${versions.length ? `目录含 ${versions.slice(0,3).map(x => x.version).join('、')}${versions.length > 3 ? ' 等' : ''}；` : ''}${entry.reason || '尚不能安装'}`;
      return `<label class="loader-option ${entry.installable ? '' : 'unavailable'}">
        <input type="radio" name="loader" value="${kind}" ${kind === 'vanilla' ? 'checked' : ''}
          ${entry.installable ? '' : 'disabled'}>
        <span class="loader-mark">${icon(kind === 'fabric' ? 'spark' : kind === 'forge' || kind === 'neoforge' ? 'settings' : 'layers')}</span>
        <span><strong>${escapeHtml(entry.name)}</strong><small>${escapeHtml(summary)}</small></span></label>`;
    }).join('');
    function showVersions() {
      const selected = form.elements.loader.value;
      const versions = byKind.get(selected)?.versions || [];
      const stable = versions.find(item => item.stable) || versions[0];
      dialog.querySelector('#loader-versions').innerHTML = selected === 'vanilla' ? '' :
        `<label class="field-label">${loaderNames[selected]} 版本
        <select class="select" name="loaderVersion">${versions.map(item =>
          `<option value="${escapeHtml(item.version)}" ${item.version === stable?.version ? 'selected' : ''}>
          ${escapeHtml(item.version)}${item.stable ? ' · 稳定版' : ''}</option>`).join('')}</select></label>`;
    }
    dialog.querySelectorAll('input[name="loader"]').forEach(input =>
      input.addEventListener('change', showVersions));
    showVersions();
    form.querySelector('.dialog-actions .primary').disabled = false;
  }
  form.addEventListener('submit', async event => {
    event.preventDefault();
    const button = event.currentTarget.querySelector('.primary');
    button.disabled = true;
    try {
      const loader = event.currentTarget.elements.loader.value;
      const loaderVersion = dialog.querySelector('[name="loaderVersion"]')?.value || null;
      const job = await api('/instances', {method:'POST', body:JSON.stringify({
        name:event.currentTarget.elements.name.value.trim(), version
      })});
      if (loader !== 'vanilla') {
        pendingLoaders[job.instanceId] = {kind:loader,version:loaderVersion};
        savePendingLoaders();
      }
      dialog.close();
      toast(loader === 'vanilla' ? '原版安装已开始。' :
        `原版安装已开始；完成后会继续安装 ${loaderNames[loader]}。`);
      await refreshLive(true);
    } catch (error) { toast(error.message); button.disabled = false; }
  });
  dialog.showModal();
  dialog.querySelector('input[name="name"]').focus();
  try {
    catalog = await api(`/loaders/${encodeURIComponent(version)}`);
    if (dialog.isConnected) renderLoaderCatalog();
  } catch (error) {
    if (!dialog.isConnected) return;
    catalog = [{kind:'vanilla',name:'原版',installable:true,reason:null,versions:[]}];
    renderLoaderCatalog();
    dialog.querySelector('#loader-versions').innerHTML =
      `<p class="quiet-note">加载器目录暂不可用：${escapeHtml(error.message)}。当前可安装原版。</p>`;
  }
}

function bindResources() {
  $('#types').querySelectorAll('button').forEach(button =>
    button.addEventListener('click', () => {
      category = button.dataset.kind;
      $('#types').querySelectorAll('button').forEach(item =>
        item.classList.toggle('active', item === button));
      $('#resource-detail').innerHTML = '';
      loadResourceInstances();
    }));
  $('#resource-form').addEventListener('submit', event => {
    event.preventDefault();
    $('#resource-detail').innerHTML = '';
    searchResources();
  });
  $('#resource-instance').addEventListener('change', event => {
    selectedInstance = event.target.value;
    localStorage.setItem('thl-instance', selectedInstance);
    $('#resource-detail').innerHTML = '';
    searchResources();
  });
  loadResourceInstances();
  refreshLive(true);
}
function drawModpackJobs() {
  const host = $('#modpack-jobs');
  if (!host) return;
  const jobs = modpackJobs.slice(0, 8);
  host.innerHTML = jobs.length ? `<h2 class="section-title">整合包安装</h2>` + jobs.map(job =>
    `<div class="row glass"><div class="row-main"><strong>${escapeHtml(job.name || '整合包')}</strong>
      <small>${escapeHtml(job.state === 'failed' ? job.error || '安装失败' : job.stage)}</small></div>
      <div class="row-right"><span class="tag ${job.state === 'failed' ? 'muted' : ''}">
      ${({queued:'排队中',running:'安装中',completed:'已安装',failed:'失败'})[job.state] || escapeHtml(job.state)}</span>
      ${job.state === 'completed' ? `<button class="link pack-launch" data-id="${escapeHtml(job.instanceId)}">前往启动 →</button>` : ''}
      ${job.state === 'failed' ? `<button class="btn secondary pack-retry" data-id="${escapeHtml(job.id)}">重新创建安装</button>` : ''}
      </div></div>`).join('') : '';
  host.querySelectorAll('.pack-launch').forEach(button => button.addEventListener('click', () => {
    selectedInstance = button.dataset.id;
    localStorage.setItem('thl-instance', selectedInstance);
    go('launch');
  }));
  host.querySelectorAll('.pack-retry').forEach(button => button.addEventListener('click', async () => {
    const job = modpackJobs.find(item => item.id === button.dataset.id);
    if (!job) return;
    button.disabled = true;
    try {
      await api('/modpacks/jobs', {method:'POST', body:JSON.stringify({
        projectId:job.projectId, versionId:job.versionId, name:job.name
      })});
      await refreshLive(true);
    } catch (error) { toast(error.message); button.disabled = false; }
  }));
}
async function loadResourceInstances() {
  try {
    instances = await api('/instances');
    if (current !== 'resources') return;
    const installed = instances.filter(item => item.state === '已安装');
    if (category !== 'modpack' && !installed.some(item => item.id === selectedInstance))
      selectedInstance = installed[0]?.id || '';
    $('#resource-instance').innerHTML = category === 'modpack' ?
      '<option value="">所有版本 · 自动创建独立实例</option>' : installed.length ? installed.map(item =>
      `<option value="${item.id}" ${item.id === selectedInstance ? 'selected' : ''}>${escapeHtml(item.name)} · ${escapeHtml(item.version)}</option>`
    ).join('') : '<option value="">先安装原版实例</option>';
    searchResources();
  } catch (error) { toast(error.message); }
}
async function searchResources() {
  if (current !== 'resources') return;
  const requestSerial = ++resourceSearchSerial;
  const host = $('#resource-list');
  const query = $('#resource-search').value.trim();
  const instance = instances.find(item => item.id === selectedInstance);
  host.innerHTML = empty('正在搜索','请稍候…');
  try {
    const parameters = new URLSearchParams({kind:category, query});
    if (instance && category !== 'modpack') parameters.set('version', instance.version);
    if (category === 'mod' &&
        ['fabric','quilt','forge','neoforge'].includes(instance?.loaderKind))
      parameters.set('loader', instance.loaderKind);
    const items = await api(`/resources?${parameters}`);
    if (current !== 'resources' || requestSerial !== resourceSearchSerial) return;
    host.innerHTML = items.length ? items.map(item => {
      const image = safeHttps(item.iconUrl);
      const link = safeHttps(item.url);
      return `<div class="row glass resource-row">
        ${image ? `<img class="resource-icon" alt="" src="${escapeHtml(image)}" loading="lazy" referrerpolicy="no-referrer">` :
        `<div class="resource-icon placeholder-icon">${icon('spark')}</div>`}
        <div class="row-main"><strong>${escapeHtml(item.name)}</strong>
        <small title="${escapeHtml(item.description)}">${escapeHtml(item.description)}</small></div>
        <div class="row-right"><span class="mini">${Number(item.downloads).toLocaleString('zh-CN')} 次下载</span>
        <button class="btn secondary resource-detail-button" data-id="${escapeHtml(item.id)}"
          data-kind="${escapeHtml(item.projectType)}">适配版本</button>
        ${link ? `<a class="link" href="${escapeHtml(link)}" target="_blank" rel="noopener noreferrer">项目页 ↗</a>` : ''}</div></div>`;
    }).join('') : empty('没有找到结果','换个关键词，或选择另一游戏实例。');
    host.querySelectorAll('.resource-detail-button').forEach(button =>
      button.addEventListener('click', () =>
        showProjectVersions(button.dataset.id, button.dataset.kind)));
  } catch (error) {
    if (current === 'resources' && requestSerial === resourceSearchSerial) {
      host.innerHTML = empty('资源暂不可用', escapeHtml(error.message));
      toast(error.message);
    }
  }
}
async function showProjectVersions(projectId, kind) {
  const host = $('#resource-detail');
  const requestSerial = ++resourceDetailSerial;
  const resourceInstanceId = selectedInstance;
  if (!resourceInstanceId && kind !== 'modpack') {
    host.innerHTML = '<div class="notice">先到“游戏版本”完成一个原版实例的安装，才能检查资源兼容性。</div>';
    host.scrollIntoView({behavior:'smooth', block:'nearest'});
    return;
  }
  host.innerHTML = `<h2 class="section-title">适配发布版</h2>${empty('正在检查兼容性','请稍候…')}`;
  try {
    const releases = await api(`/resources/${encodeURIComponent(projectId)}/versions` +
      (kind === 'modpack' ? '' : `?instanceId=${encodeURIComponent(resourceInstanceId)}`));
    if (current !== 'resources' || requestSerial !== resourceDetailSerial) return;
    const instance = instances.find(item => item.id === selectedInstance);
    const canInstall = kind === 'shader' || kind === 'resourcepack' ||
      (kind === 'mod' && ['fabric','quilt','forge','neoforge'].includes(instance?.loaderKind)) ||
      kind === 'modpack';
    const warning = canInstall ? '' : `<div class="notice">${kind === 'modpack' ?
      '先安装与整合包匹配的游戏加载器，并选择专用于该整合包的实例。' :
      '模组需要对应加载器。请先到“版本下载”为此实例安装 Fabric、Quilt、Forge 或 NeoForge。'}</div>`;
    host.innerHTML = `<h2 class="section-title">${resourceKinds[kind] || '资源'} · 适配发布版</h2>${warning}
      ${kind === 'modpack' && canInstall ? '<p class="quiet-note">自动创建独立实例，并按整合包要求安装游戏、加载器和文件；进度显示在资源页。</p>' : ''}
      <div class="stack">${releases.length ? releases.slice(0, 30).map(release =>
      `<div class="row glass"><div class="row-main"><strong>${escapeHtml(release.name)}</strong>
      <small>${escapeHtml(release.versionNumber)} · ${release.loaders.map(escapeHtml).join('、') || '未注明加载器'}${kind === 'modpack' ? ` · Minecraft ${release.gameVersions.map(escapeHtml).join('、')}` : ''}</small></div>
      <div class="row-right"><span class="tag muted">${escapeHtml(release.versionType)}</span>
      ${canInstall && (kind === 'shader' || kind === 'resourcepack' || kind === 'modpack' ||
        release.loaders.includes(instance?.loaderKind)) ? `<button class="btn primary install-resource" data-project="${escapeHtml(projectId)}"
        data-version="${escapeHtml(release.id)}">${kind === 'modpack' ? '创建并安装' : '下载并校验'}</button>` : ''}</div></div>`).join('') :
      empty('没有兼容的发布版','检查实例版本或打开项目页查看说明。')}</div>`;
    host.querySelectorAll('.install-resource').forEach(button =>
      button.addEventListener('click', async () => {
        button.disabled = true;
        button.textContent = '下载与校验中…';
        try {
          const result = await api(kind === 'modpack' ? '/modpacks/jobs' : '/resources/install', {
            method:'POST', body:JSON.stringify({
              instanceId:resourceInstanceId || null, projectId:button.dataset.project,
              versionId:button.dataset.version
            })});
          toast(kind === 'modpack' ? '整合包安装任务已加入队列。' : result.message || '资源已下载并校验。');
          button.textContent = kind === 'modpack' ? '已加入队列' : '已安装';
          if (kind === 'modpack') await refreshLive(true);
        } catch (error) {
          toast(error.message);
          button.textContent = '重试下载';
          button.disabled = false;
        }
      }));
    host.scrollIntoView({behavior:'smooth', block:'nearest'});
  } catch (error) {
    if (current === 'resources' && requestSerial === resourceDetailSerial) {
      host.innerHTML = `<div class="notice">${escapeHtml(error.message)}</div>`;
      toast(error.message);
    }
  }
}

function bindAccounts() {
  $('#account-form').addEventListener('submit', async event => {
    event.preventDefault();
    const input = event.currentTarget.elements.name;
    try {
      await api('/accounts/offline', {method:'POST', body:JSON.stringify({name:input.value.trim()})});
      input.value = '';
      toast('本地离线名称已保存。');
      drawOfflineAccounts();
    } catch (error) { toast(error.message); }
  });
  $('#ms-config-form').addEventListener('submit', async event => {
    event.preventDefault();
    const clientId = event.currentTarget.elements.clientId.value.trim();
    try {
      await api('/account/microsoft/config', {method:'POST', body:JSON.stringify({clientId})});
      toast('THL 应用客户端 ID 已保存。');
      await loadMicrosoft();
    } catch (error) { toast(error.message); }
  });
  $('#ms-login').addEventListener('click', startDeviceSignIn);
  drawOfflineAccounts();
  loadMicrosoft();
}
async function drawOfflineAccounts() {
  try {
    const accounts = await api('/accounts');
    offlineAccounts = accounts;
    if (!accounts.some(item => item.id === selectedOfflineAccount)) {
      selectedOfflineAccount = accounts[0]?.id || '';
      localStorage.setItem('thl-offline-account', selectedOfflineAccount);
    }
    if (current !== 'accounts') return;
    $('#account-list').innerHTML = accounts.length ? accounts.map(account =>
      `<div class="row glass"><div class="row-main"><strong>${escapeHtml(account.name)}</strong>
      <small>仅本机离线名称 · ${new Date(account.createdAt).toLocaleDateString('zh-CN')}</small></div>
      <button class="link danger remove-offline" data-id="${account.id}">删除</button></div>`
    ).join('') : empty('还没有本地名称','可以在上方保存一个名称。');
    $('#account-list').querySelectorAll('.remove-offline').forEach(button =>
      button.addEventListener('click', async () => {
        if (!confirm('删除此本地离线名称？')) return;
        try {
          await api(`/accounts/${button.dataset.id}`, {method:'DELETE'});
          drawOfflineAccounts();
        } catch (error) { toast(error.message); }
      }));
  } catch (error) { toast(error.message); }
}
async function loadMicrosoft() {
  try {
    const [status, accounts] = await Promise.all([
      api('/account/microsoft/status'), api('/accounts/microsoft')
    ]);
    if (current !== 'accounts') return;
    microsoftAccounts = accounts;
    $('#ms-status').textContent = status.message;
    $('#ms-login').disabled = !status.configured;
    $('#ms-account-list').innerHTML = accounts.length ? accounts.map(account =>
      `<div class="row glass"><div class="row-main"><strong>${escapeHtml(account.name)}</strong>
      <small>已验证 Minecraft Java 资格 · 上次验证 ${new Date(account.lastVerifiedAt).toLocaleString('zh-CN')}</small></div>
      <div class="row-right"><button class="btn secondary use-ms" data-id="${account.id}"
      ${account.id === selectedAccount ? 'disabled' : ''}>${account.id === selectedAccount ? '当前使用' : '设为启动账户'}</button>
      <button class="link danger remove-ms" data-id="${account.id}">移除</button></div></div>`
    ).join('') : empty('还没有已验证的微软账户','配置应用 ID 后使用微软设备授权。');
    $('#ms-account-list').querySelectorAll('.use-ms').forEach(button =>
      button.addEventListener('click', () => {
        selectedAccount = button.dataset.id;
        localStorage.setItem('thl-account', selectedAccount);
        loadMicrosoft();
      }));
    $('#ms-account-list').querySelectorAll('.remove-ms').forEach(button =>
      button.addEventListener('click', async () => {
        if (!confirm('从此电脑移除这个微软账户的授权？')) return;
        try {
          await api(`/accounts/microsoft/${button.dataset.id}`, {method:'DELETE'});
          loadMicrosoft();
        } catch (error) { toast(error.message); }
      }));
  } catch (error) { toast(error.message); }
}
async function startDeviceSignIn() {
  const button = $('#ms-login');
  button.disabled = true;
  try {
    const session = await api('/account/microsoft/device', {method:'POST'});
    if (current !== 'accounts') return;
    showDeviceState(session);
    clearInterval(deviceTimer);
    deviceTimer = setInterval(async () => {
      try {
        const state = await api(`/account/microsoft/device/${session.id}`);
        if (current !== 'accounts') return;
        showDeviceState(state);
        if (['completed','failed'].includes(state.state) ||
            new Date(state.expiresAt).getTime() < Date.now()) {
          clearInterval(deviceTimer);
          deviceTimer = null;
          button.disabled = false;
          if (state.state === 'completed') {
            toast('微软授权和 Minecraft Java 资格验证已完成。');
            loadMicrosoft();
          }
        }
      } catch (error) {
        clearInterval(deviceTimer);
        deviceTimer = null;
        button.disabled = false;
        toast(error.message);
      }
    }, 3500);
  } catch (error) {
    button.disabled = false;
    toast(error.message);
  }
}
function showDeviceState(session) {
  const host = $('#device-state');
  if (!host) return;
  if (session.state === 'completed') {
    host.innerHTML = `<div class="notice">已验证账户：${escapeHtml(session.account?.name || '')}。现在可以到“启动”页启动已安装的游戏。</div>`;
    return;
  }
  if (session.state === 'failed') {
    host.innerHTML = `<div class="notice">授权失败：${escapeHtml(session.error || '请重新尝试。')}</div>`;
    return;
  }
  const url = safeHttps(session.verificationUri);
  const allowed = url && /(^|\.)microsoft\.com$|(^|\.)microsoftonline\.com$/.test(new URL(url).hostname);
  host.innerHTML = `<div class="device-panel"><div>在微软官方页面输入设备码：</div>
    <strong class="device-code">${escapeHtml(session.userCode)}</strong>
    ${allowed ? `<a class="btn secondary" href="${escapeHtml(url)}" target="_blank" rel="noopener noreferrer">打开微软授权页面 ↗</a>` :
    '<span>请在微软官方设备登录页面输入设备码。</span>'}
    <small>状态：${session.state === 'verifying' ? '正在验证游戏资格' : '等待微软授权'}
    · 有效至 ${new Date(session.expiresAt).toLocaleTimeString('zh-CN')}</small></div>`;
}
function avatarMarkup() {
  if (avatarDataUrl) return `<img src="${avatarDataUrl}" alt="已导入的皮肤头像">`;
  // 原版 Steve PNG 直接取自 Minecraft 1.21.1 客户端 JAR。一个 64×64 皮肤
  // 包含身体各面；两层背景只显示前脸 (8,8) 与帽子层 (40,8)，没有重新绘画头像。
  // background-size 放大 8 倍，位置百分比按 (64 - 8) 个原图像素计算。
  return `<span role="img" aria-label="Minecraft 原版史蒂夫头像"
    style="display:block;width:100%;height:100%;image-rendering:pixelated;
    background-image:url('/assets/steve.png'),url('/assets/steve.png');
    background-size:800% 800%;background-repeat:no-repeat;
    background-position:71.428571% 14.285714%,14.285714% 14.285714%"></span>`;
}
async function loadSkin() {
  try {
    const response = await fetch('/api/skins/local', {cache:'no-store'});
    if (response.status === 404) { skinInfo = null; avatarDataUrl = ''; }
    else {
      if (!response.ok) throw Error(`读取皮肤失败 (${response.status})`);
      skinInfo = await response.json();
      const url = skinInfo?.url;
      if (!url || !url.startsWith('/api/skins/local/image')) throw Error('皮肤预览地址无效。');
      const image = new Image();
      await new Promise((resolve, reject) => {
        image.onload = resolve;
        image.onerror = () => reject(Error('皮肤图像无法读取。'));
        image.src = url + '&t=' + Date.now();
      });
      const canvas = document.createElement('canvas');
      // 皮肤的前脸与帽子层本身各为 8×8 像素。保留原始像素和透明区域，
      // 再由 CSS 做最近邻放大；这样导入后的头像不会继承默认头像的圆角底框。
      // 学习重点：Canvas 的 drawImage 裁剪参数和透明图层的绘制顺序。
      canvas.width = canvas.height = 8;
      const ctx = canvas.getContext('2d');
      ctx.imageSmoothingEnabled = false;
      ctx.drawImage(image, 8, 8, 8, 8, 0, 0, 8, 8);
      ctx.drawImage(image, 40, 8, 8, 8, 0, 0, 8, 8);
      avatarDataUrl = canvas.toDataURL('image/png');
    }
  } catch (error) { skinInfo = null; avatarDataUrl = ''; toast(error.message); }
  if (current === 'launch') drawHomeLaunch();
  if (current === 'personalize') { drawSkinPreview(); drawOfficialSkinPanel(); }
  return Boolean(skinInfo && avatarDataUrl);
}
function drawSkinPreview() {
  const host = $('#skin-preview');
  if (!host) return;
  host.innerHTML = `<div class="skin-avatar preview ${avatarDataUrl ? 'skin-avatar-custom' : ''}">${avatarMarkup()}</div>
    <div><strong>${skinInfo ? '本机皮肤已导入' : '使用默认头像'}</strong>
    <small>${skinInfo ? `${skinInfo.model === 'alex' ? '艾利克斯' : '史蒂夫'}模型 · ${skinInfo.width} × ${skinInfo.height} PNG` :
      '选择 PNG，并指定史蒂夫或艾利克斯模型。'}</small></div>`;
  if (skinInfo) {
    const selected = document.querySelector(`#skin-form input[name="model"][value="${skinInfo.model}"]`);
    if (selected) selected.checked = true;
  }
}
function applyTheme(theme) {
  const selected = themes.some(item => item[0] === theme) ? theme : 'blue';
  document.documentElement.dataset.theme = selected;
  // 浏览器启动时先读本机缓存，服务端设置返回后再用这里的值覆盖，避免主题闪色。
  // 服务端 settings.json 仍是最终设置；localStorage 只负责首次绘制的视觉连续性。
  try { localStorage.setItem('thl-theme', selected); } catch { }
}
async function loadSettings() {
  try {
    settings = await api('/settings');
    applyTheme(settings.theme);
    if (current === 'settings') render();
    if (current === 'personalize') {
      document.querySelectorAll('.theme-option').forEach(button =>
        button.classList.toggle('active', button.dataset.theme === settings.theme));
    }
  } catch (error) { toast(error.message); }
}
function bindPersonalize() {
  drawSkinPreview();
  loadOfficialSkinAccounts();
  $('#skin-form').addEventListener('submit', async event => {
    event.preventDefault();
    const button = event.currentTarget.querySelector('button[type="submit"],button.btn');
    const file = event.currentTarget.elements.file.files[0];
    if (!file) return;
    button.disabled = true;
    try {
      const body = new FormData();
      body.append('file', file);
      body.append('model', event.currentTarget.elements.model.value);
      const response = await fetch('/api/skins/local', {method:'POST', body});
      const result = await response.json().catch(() => null);
      if (!response.ok) throw Error(result?.error || `皮肤导入失败 (${response.status})`);
      skinInfo = result;
      if (!await loadSkin()) throw Error('皮肤已保存，但头像预览读取失败。');
      drawOfficialSkinPanel();
      toast('皮肤已保存到 THL 本机预览。');
    } catch (error) { toast(error.message); }
    finally { button.disabled = false; }
  });
  $('#theme-grid').querySelectorAll('.theme-option').forEach(button =>
    button.addEventListener('click', async () => {
      const previous = settings;
      button.disabled = true;
      try {
        const next = {memoryMb:settings.memoryMb, theme:button.dataset.theme,
          windowWidth:settings.windowWidth, windowHeight:settings.windowHeight};
        settings = await api('/settings', {method:'PUT', body:JSON.stringify(next)});
        applyTheme(settings.theme);
        $('#theme-grid').querySelectorAll('.theme-option').forEach(item =>
          item.classList.toggle('active', item.dataset.theme === settings.theme));
      } catch (error) { settings = previous; toast(error.message); }
      finally { button.disabled = false; }
    }));
}
async function loadOfficialSkinAccounts() {
  try { microsoftAccounts = await api('/accounts/microsoft'); }
  catch (error) { toast(error.message); microsoftAccounts = []; }
  if (current === 'personalize') drawOfficialSkinPanel();
}
function drawOfficialSkinPanel() {
  const host = $('#official-skin-panel');
  if (!host) return;
  host.innerHTML = microsoftAccounts.length && skinInfo ?
    `<form id="official-skin-form" class="form form-top">
      <label class="field-label">应用到正版账号<select class="select" name="accountId">
      ${microsoftAccounts.map(account => `<option value="${escapeHtml(account.id)}"
        ${account.id === selectedAccount ? 'selected' : ''}>${escapeHtml(account.name)}</option>`).join('')}
      </select></label><button class="btn secondary">上传到 Minecraft</button></form>` :
    `<p class="quiet-note">${skinInfo ? '要应用到游戏内，请先到“账户”完成正版授权。' :
      '保存 PNG 后可选择已验证的正版账号上传。'}</p>`;
  const form = host.querySelector('#official-skin-form');
  form?.addEventListener('submit', async event => {
    event.preventDefault();
    const button = form.querySelector('button');
    button.disabled = true;
    button.textContent = '正在提交…';
    try {
      const id = form.elements.accountId.value;
      const result = await api(`/skins/microsoft/${encodeURIComponent(id)}`, {method:'POST'});
      toast(result.message);
    } catch (error) { toast(error.message); }
    finally { button.disabled = false; button.textContent = '上传到 Minecraft'; }
  });
}
function bindSettings() {
  $('#settings-form').addEventListener('submit', async event => {
    event.preventDefault();
    const button = event.currentTarget.querySelector('button');
    button.disabled = true;
    try {
      const form = event.currentTarget.elements;
      settings = await api('/settings', {method:'PUT', body:JSON.stringify({
        theme:settings.theme,
        memoryMb:Number(form.memoryMb.value), windowWidth:Number(form.windowWidth.value),
        windowHeight:Number(form.windowHeight.value)
      })});
      toast('启动参数已保存，下次启动游戏时生效。');
    } catch (error) { toast(error.message); }
    finally { button.disabled = false; }
  });
}

// 游戏文件的真实路径由服务端管理：此处只传“自动/手动”的选择。
// 手动导入使用已有 .minecraft 目录，不上传其全部文件；WebView2 的原生选取器只返回路径。
// 学习重点：表单 radio、fetch/await 与桌面宿主的 postMessage 消息。
function drawGameDirectory() {
  const form = $('#game-directory-form');
  if (!form) return;
  const mode = gameDirectory.mode === 'manual' ? 'manual' : 'automatic';
  form.elements.mode.value = mode;
  form.elements.gameRoot.value = mode === 'manual' ? (gameDirectory.selectedRoot || '') : '';
  $('#automatic-root').textContent = gameDirectory.automaticRoot || '正在读取路径…';
  $('#game-directory-current').textContent = gameDirectory.gameRoot || '尚未确定';
  const manual = $('#game-directory-manual');
  manual.hidden = mode !== 'manual';
  form.elements.gameRoot.required = mode === 'manual';

  const notice = $('#game-directory-restart');
  notice.hidden = !gameDirectory.restartRequired;
  if (!gameDirectory.restartRequired) { notice.replaceChildren(); return; }
  const target = escapeHtml(gameDirectory.selectedRoot || gameDirectory.automaticRoot || '所选目录');
  const canRestart = Boolean(window.chrome?.webview?.postMessage);
  notice.innerHTML = `<strong>目录已保存，重启后使用：${target}</strong><br>
    ${canRestart ? '重启会中断正在进行的下载，请先确认任务状态。' :
      '请关闭启动器和 THL.Launcher 本地服务，再重新打开启动器。'}
    ${canRestart ? '<button class="btn secondary game-directory-restart-button" type="button">立即重启启动器</button>' : ''}`;
  notice.querySelector('button')?.addEventListener('click', () =>
    window.chrome.webview.postMessage({type:'thl.restartForGameRoot'}));
}
async function loadGameDirectory() {
  try {
    gameDirectory = await api('/game-directory');
    drawGameDirectory();
  } catch (error) {
    const current = $('#game-directory-current');
    if (current) current.textContent = '目录读取失败';
    toast(error.message);
  }
}
function bindGameDirectory() {
  const form = $('#game-directory-form');
  form.querySelectorAll('input[name="mode"]').forEach(input =>
    input.addEventListener('change', () => {
      const manual = form.elements.mode.value === 'manual';
      $('#game-directory-manual').hidden = !manual;
      form.elements.gameRoot.required = manual;
    }));
  $('#pick-game-root').addEventListener('click', () => {
    if (!window.chrome?.webview?.postMessage) {
      toast('网页预览请直接填写路径；桌面启动器可浏览选择文件夹。');
      return;
    }
    window.chrome.webview.postMessage({type:'thl.pickGameRoot'});
  });
  form.addEventListener('submit', async event => {
    event.preventDefault();
    const button = form.querySelector('button[type="submit"]');
    button.disabled = true;
    try {
      const mode = form.elements.mode.value;
      const next = mode === 'manual' ? {mode, gameRoot:form.elements.gameRoot.value.trim()} : {mode};
      gameDirectory = await api('/game-directory', {method:'PUT', body:JSON.stringify(next)});
      drawGameDirectory();
      toast(gameDirectory.restartRequired ? '游戏目录已保存，请重启启动器后使用。' : '游戏目录已保存。');
    } catch (error) { toast(error.message); }
    finally { button.disabled = false; }
  });
  loadGameDirectory();
}

// Windows 的原生 select 展开列表无法沿用启动器主题。这里在 select 旁边放一个
// 可操作的按钮和列表，原 select 继续保存真实值，供原有表单与 change 事件读取。
// MutationObserver 属于 DOM 观察 API：页面和对话框以后动态生成 select 时也会自动增强。
const comboStates = new Map();
let openedCombo = null, comboSerial = 0, comboScanQueued = false;

function comboLabel(select) {
  const explicit = select.getAttribute('aria-label');
  if (explicit) return explicit;
  const label = select.closest('label');
  const text = [...(label?.childNodes || [])].find(node => node.nodeType === Node.TEXT_NODE)?.textContent.trim();
  return text || '选择项目';
}
function closeCombo(restoreFocus = false) {
  if (!openedCombo) return;
  const state = openedCombo;
  openedCombo = null;
  if (state.menu.matches(':popover-open')) state.menu.hidePopover();
  state.button.setAttribute('aria-expanded', 'false');
  state.button.removeAttribute('aria-activedescendant');
  if (restoreFocus && state.button.isConnected) state.button.focus();
}
function comboActive(state, index, scroll = true) {
  const enabled = [...state.select.options].map((option, i) => option.disabled ? -1 : i).filter(i => i >= 0);
  if (!enabled.length) return;
  state.active = enabled.includes(index) ? index : enabled[0];
  state.menu.querySelectorAll('.thl-combo-option').forEach(option =>
    option.classList.toggle('active', Number(option.dataset.index) === state.active));
  const activeOption = state.menu.querySelector(`[data-index="${state.active}"]`);
  if (activeOption) {
    state.button.setAttribute('aria-activedescendant', activeOption.id);
    if (scroll) activeOption.scrollIntoView({block:'nearest'});
  }
}
function comboMove(state, step) {
  const enabled = [...state.select.options].map((option, i) => option.disabled ? -1 : i).filter(i => i >= 0);
  if (!enabled.length) return;
  const position = enabled.indexOf(state.active);
  comboActive(state, enabled[Math.max(0, Math.min(enabled.length - 1, position + step))]);
}
function comboChoose(state, index) {
  if (index < 0 || state.select.options[index]?.disabled) return;
  state.select.selectedIndex = index;
  closeCombo();
  // change 可能会同步重绘整个页面，所以先关闭浮层，再通知原有业务代码。
  state.select.dispatchEvent(new Event('change', {bubbles:true}));
  if (state.button.isConnected) state.button.focus();
}
function comboPosition(state) {
  const rect = state.button.getBoundingClientRect();
  const margin = 8;
  const availableBelow = window.innerHeight - rect.bottom - margin;
  const availableAbove = rect.top - margin;
  const height = Math.min(320, Math.max(150, Math.max(availableBelow, availableAbove)));
  const above = availableBelow < Math.min(240, height) && availableAbove > availableBelow;
  const menu = state.menu;
  menu.style.left = `${Math.max(margin, Math.min(rect.left, window.innerWidth - rect.width - margin))}px`;
  menu.style.width = `${Math.min(rect.width, window.innerWidth - 2 * margin)}px`;
  menu.style.maxHeight = `${height}px`;
  menu.style.top = above ? `${Math.max(margin, rect.top - height - 4)}px` : `${Math.min(window.innerHeight - margin, rect.bottom + 4)}px`;
  menu.style.right = 'auto';
  menu.style.bottom = 'auto';
}
function openCombo(state) {
  if (state.select.disabled) return;
  if (openedCombo === state) { closeCombo(true); return; }
  closeCombo();
  syncCombo(state);
  state.menu.replaceChildren(...[...state.select.options].map((item, index) => {
    const option = document.createElement('div');
    option.id = `${state.menu.id}-option-${index}`;
    option.className = `thl-combo-option${item.disabled ? ' disabled' : ''}${item.selected ? ' selected' : ''}`;
    option.role = 'option';
    option.dataset.index = index;
    option.setAttribute('aria-selected', String(item.selected));
    option.setAttribute('aria-disabled', String(item.disabled));
    option.textContent = item.textContent;
    option.addEventListener('pointerdown', event => event.preventDefault());
    option.addEventListener('click', () => comboChoose(state, index));
    option.addEventListener('pointermove', () => { if (!item.disabled) comboActive(state, index, false); });
    return option;
  }));
  comboPosition(state);
  state.menu.showPopover();
  openedCombo = state;
  state.button.setAttribute('aria-expanded', 'true');
  comboActive(state, state.select.selectedIndex);
}
function syncCombo(state) {
  const selected = state.select.selectedOptions[0];
  const value = selected?.textContent || '请选择';
  if (state.value.textContent !== value) state.value.textContent = value;
  state.button.disabled = state.select.disabled;
  state.button.setAttribute('aria-label', `${comboLabel(state.select)}：${value}`);
  // 列表内容变化时结束当前交互；下一次展开会读取最新的 option 集合。
  if (openedCombo === state && state.menu.childElementCount !== state.select.options.length) closeCombo();
}
function enhanceCombo(select) {
  if (comboStates.has(select)) return;
  select.id ||= `thl-select-${++comboSerial}`;
  const wrap = document.createElement('div');
  wrap.className = 'thl-combo';
  wrap.dataset.for = select.id;
  const button = document.createElement('button');
  button.type = 'button';
  button.className = 'thl-combo-button';
  button.role = 'combobox';
  button.setAttribute('aria-haspopup', 'listbox');
  button.setAttribute('aria-expanded', 'false');
  const value = document.createElement('span');
  value.className = 'thl-combo-value';
  const chevron = document.createElement('span');
  chevron.className = 'thl-combo-chevron';
  chevron.setAttribute('aria-hidden', 'true');
  button.append(value, chevron);
  wrap.append(button);
  select.insertAdjacentElement('afterend', wrap);
  select.classList.add('thl-native-select');
  select.tabIndex = -1;
  select.setAttribute('aria-hidden', 'true');

  const menu = document.createElement('div');
  menu.id = `thl-combo-menu-${++comboSerial}`;
  menu.className = 'thl-combo-menu';
  menu.role = 'listbox';
  menu.setAttribute('popover', 'manual');
  (select.closest('dialog') || document.body).append(menu);
  button.setAttribute('aria-controls', menu.id);
  const state = {select, wrap, button, value, menu, active:-1, search:'', searchTimer:0};
  comboStates.set(select, state);
  syncCombo(state);
  select.addEventListener('change', () => syncCombo(state));
  select.addEventListener('invalid', event => {
    // required 的原控件仍参与浏览器校验；把错误反馈放在可见的按钮上。
    event.preventDefault();
    button.focus();
    toast(`请选择${comboLabel(select)}`);
  });
  button.addEventListener('click', () => openCombo(state));
  button.addEventListener('keydown', event => {
    const key = event.key;
    if (key === 'Escape' && openedCombo === state) { event.preventDefault(); closeCombo(true); return; }
    if (key === 'Tab') { closeCombo(); return; }
    if (key === 'ArrowDown' || key === 'ArrowUp' || key === 'Home' || key === 'End') {
      event.preventDefault();
      if (openedCombo !== state) openCombo(state);
      if (key === 'Home') comboMove(state, -state.select.options.length);
      else if (key === 'End') comboMove(state, state.select.options.length);
      else comboMove(state, key === 'ArrowDown' ? 1 : -1);
      return;
    }
    if (key === 'Enter' || key === ' ') {
      event.preventDefault();
      if (openedCombo === state) comboChoose(state, state.active);
      else openCombo(state);
      return;
    }
    if (key.length === 1 && !event.ctrlKey && !event.metaKey && !event.altKey) {
      if (openedCombo !== state) openCombo(state);
      state.search += key.toLocaleLowerCase();
      clearTimeout(state.searchTimer);
      state.searchTimer = setTimeout(() => { state.search = ''; }, 650);
      const found = [...state.select.options].findIndex(item =>
        !item.disabled && item.textContent.toLocaleLowerCase().startsWith(state.search));
      if (found >= 0) comboActive(state, found);
    }
  });
}
function scanCombos() {
  comboScanQueued = false;
  document.querySelectorAll('select.select').forEach(select => {
    enhanceCombo(select);
    syncCombo(comboStates.get(select));
  });
  for (const [select, state] of comboStates) {
    if (select.isConnected) continue;
    if (openedCombo === state) closeCombo();
    state.menu.remove();
    state.wrap.remove();
    clearTimeout(state.searchTimer);
    comboStates.delete(select);
  }
}
const comboObserver = new MutationObserver(() => {
  if (!comboScanQueued) { comboScanQueued = true; queueMicrotask(scanCombos); }
});
comboObserver.observe(document.body, {subtree:true, childList:true});
document.addEventListener('pointerdown', event => {
  if (openedCombo && !openedCombo.wrap.contains(event.target) && !openedCombo.menu.contains(event.target)) closeCombo();
}, true);
document.addEventListener('focusin', event => {
  if (openedCombo && !openedCombo.wrap.contains(event.target) && !openedCombo.menu.contains(event.target)) closeCombo();
});
window.addEventListener('scroll', event => {
  if (openedCombo && event.target !== openedCombo.menu) closeCombo();
}, true);
window.addEventListener('resize', () => closeCombo());

// 仅在用户真正滚动时显示滚动条，停下后恢复透明。
// 两个容器分别是整页与左侧导航；学习滚动事件、Map 与 setTimeout 去抖。
const scrollTimers = new Map();
function revealScrollbar(element) {
  element.classList.add('is-scrolling');
  clearTimeout(scrollTimers.get(element));
  scrollTimers.set(element, setTimeout(() => {
    element.classList.remove('is-scrolling');
    scrollTimers.delete(element);
  }, 900));
}
window.addEventListener('scroll', () => {
  revealScrollbar(document.documentElement);
  revealScrollbar(document.body);
}, {passive:true});
document.querySelector('.sidebar')?.addEventListener('scroll', event =>
  revealScrollbar(event.currentTarget), {passive:true});

// 桌面版通过 WebView2 消息让 WinForms 关闭真正的窗口；网页预览不展示此按钮，
// 避免浏览器页面出现一个无法关闭桌面程序的假功能。学习重点：可选链、事件监听和宿主通信。
const closeLauncherButton = $('#close-launcher');
if (window.chrome?.webview?.postMessage) {
  closeLauncherButton.hidden = false;
  closeLauncherButton.addEventListener('click', () =>
    window.chrome.webview.postMessage({type:'thl.close'}));
  window.chrome.webview.addEventListener('message', event => {
    if (event.data?.type !== 'thl.gameRootPicked' || typeof event.data.path !== 'string') return;
    const form = $('#game-directory-form');
    if (!form) return;
    form.querySelector('input[name="mode"][value="manual"]').checked = true;
    form.elements.gameRoot.value = event.data.path;
    $('#game-directory-manual').hidden = false;
    form.elements.gameRoot.required = true;
  });
}

nav();
render();
loadSettings();
loadSkin();
refreshServiceStatus();
setInterval(() => refreshLive(false), 3000);
setInterval(refreshServiceStatus, 15000);
