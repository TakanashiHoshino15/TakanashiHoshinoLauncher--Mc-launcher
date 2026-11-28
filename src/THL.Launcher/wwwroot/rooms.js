// 联机界面只展示房间状态并调用本地 API。实际 TCP 转发和兼容检查在 C# 中执行。
// 学习重点：async/await、FormData、事件监听；对应 Program.cs 的 /api/rooms 路由。
let roomSnapshot = null;
let roomRequestBusy = false;
// 第三方工具独立于 THL 自建中继：两个面板共用“联机”页，但会话与安全边界不能混写。
// 学习重点：本地状态只保存所选标签；房间是否真正建立必须从 C# 服务查询。
let netherNodeSnapshot = null;
let netherNodeBusy = false;
let roomMode = localStorage.getItem('thl-room-mode') === 'relay' ? 'relay' : 'quick';

function roomInstanceOptions(list) {
  const ready = list.filter(item => item.state === '已安装');
  return ready.length ? ready.map(item =>
    `<option value="${escapeHtml(item.id)}" ${item.id === selectedInstance ? 'selected' : ''}>` +
    `${escapeHtml(item.name)} · ${escapeHtml(item.version)}` +
    `${item.loaderKind ? ` · ${escapeHtml(item.loaderKind)} ${escapeHtml(item.loaderVersion || '')}` : ''}</option>`
  ).join('') : '<option value="">请先安装游戏版本</option>';
}

function roomStatusMarkup(status) {
  if (!status) return '<div class="notice">正在读取联机状态…</div>';
  const configured = Boolean(status.relayConfigured);
  const title = status.phase === '房主' ? '房间已创建' : status.phase === '访客' ? '已加入房间' :
    configured ? '中继已配置' : '尚未配置中继';
  return `<div class="room-state ${status.roomCode || status.localAddress ? 'connected' : ''}">
    <div class="room-state-heading"><span class="status-dot ${configured ? '' : 'disconnected'}"></span>
      <strong>${title}</strong></div>
    <p>${escapeHtml(status.message || (configured ? '可以创建或加入房间。' :
      '需先配置自建中继服务。'))}</p>
    ${status.roomCode ? `<div class="room-credential"><span>房间号</span><code>${escapeHtml(status.roomCode)}</code>
      <button type="button" class="link" data-copy-room="code">复制</button></div>` : ''}
    ${status.inviteKey ? `<div class="room-credential"><span>邀请密钥</span><code>${escapeHtml(status.inviteKey)}</code>
      <button type="button" class="link" data-copy-room="key">复制</button></div>` : ''}
    ${status.localAddress ? `<div class="room-credential"><span>游戏连接地址</span>
      <code>${escapeHtml(status.localAddress)}</code>
      <button type="button" class="link" data-copy-room="address">复制</button></div>` : ''}
    ${status.roomCode || status.localAddress ? '<button type="button" id="room-close" class="btn secondary">关闭联机</button>' : ''}
  </div>`;
}

function drawRoomStatus() {
  const host = document.querySelector('#room-status');
  if (!host) return;
  host.innerHTML = roomStatusMarkup(roomSnapshot);
  host.querySelectorAll('[data-copy-room]').forEach(button => button.addEventListener('click', async () => {
    const value = button.dataset.copyRoom === 'code' ? roomSnapshot?.roomCode :
      button.dataset.copyRoom === 'key' ? roomSnapshot?.inviteKey : roomSnapshot?.localAddress;
    if (!value) return;
    try { await navigator.clipboard.writeText(value); toast('已复制。'); }
    catch { toast('无法自动复制，请选中内容后手动复制。'); }
  }));
  host.querySelector('#room-close')?.addEventListener('click', async () => {
    if (roomRequestBusy) return;
    roomRequestBusy = true;
    try { roomSnapshot = await api('/rooms', {method:'DELETE'}); drawRoomStatus(); toast('联机已关闭。'); }
    catch (error) { toast(error.message); }
    finally { roomRequestBusy = false; }
  });
}

async function refreshRoomStatus() {
  if (current !== 'rooms' || roomMode !== 'relay' || roomRequestBusy) return;
  try { roomSnapshot = await api('/rooms'); drawRoomStatus(); }
  catch (error) { roomSnapshot = null; toast(error.message); }
}

function netherNodeStatusMarkup(status) {
  if (!status) return '<div class="room-state">正在读取第三方联机状态…</div>';
  const phase = status.phase || '空闲';
  const title = phase === '房主' ? '已生成加入代码' :
    phase === '访客' ? '本机连接入口已就绪' : phase;
  const pending = typeof status.pendingFriend === 'string' ? status.pendingFriend :
    status.pendingFriend?.name || status.pendingFriend?.id || '';
  return `<div class="room-state ${status.code || status.localAddress ? 'connected' : ''}">
    <div class="room-state-heading"><span class="status-dot ${status.installed ? '' : 'disconnected'}"></span>
      <strong>${escapeHtml(title)}</strong></div>
    <p>${escapeHtml(status.message || '')}</p>
    ${status.code ? `<div class="room-credential"><span>加入代码</span><code>${escapeHtml(status.code)}</code>
      <button type="button" class="link" data-copy-nethernode="code">复制</button></div>` : ''}
    ${status.localAddress ? `<div class="room-credential"><span>游戏地址</span>
      <code>${escapeHtml(status.localAddress)}</code>
      <button type="button" class="link" data-copy-nethernode="localAddress">复制</button></div>` : ''}
    ${pending && phase === '房主' ? `<div class="room-approval"><p>有访客请求加入（名称未验证）：<strong>${escapeHtml(pending)}</strong></p>
      <button type="button" class="btn primary" data-nethernode-approve="true">允许加入</button>
      <button type="button" class="btn secondary" data-nethernode-approve="false">拒绝</button></div>` : ''}
    ${status.installed && ['连接中','房主','访客','失败'].includes(phase) ?
      '<button type="button" id="nethernode-close" class="btn secondary">关闭快速联机</button>' : ''}
  </div>`;
}

function drawNetherNodeStatus() {
  const host = document.querySelector('#nethernode-status');
  if (!host) return;
  host.innerHTML = netherNodeStatusMarkup(netherNodeSnapshot);
  host.querySelectorAll('[data-copy-nethernode]').forEach(button => button.addEventListener('click', async () => {
    const value = netherNodeSnapshot?.[button.dataset.copyNethernode];
    if (!value) return;
    try { await navigator.clipboard.writeText(value); toast('已复制。'); }
    catch { toast('复制失败，请手动选中代码或地址复制。'); }
  }));
  host.querySelectorAll('[data-nethernode-approve]').forEach(button => button.addEventListener('click', async () => {
    if (netherNodeBusy) return;
    netherNodeBusy = true;
    button.disabled = true;
    try {
      netherNodeSnapshot = await api('/nethernode/approve', {method:'POST',
        body:JSON.stringify({allow:button.dataset.nethernodeApprove === 'true'})});
      drawNetherNodeStatus();
    } catch (error) { toast(error.message); }
    finally { netherNodeBusy = false; }
  }));
  host.querySelector('#nethernode-close')?.addEventListener('click', async event => {
    if (netherNodeBusy) return;
    netherNodeBusy = true;
    event.currentTarget.disabled = true;
    try { netherNodeSnapshot = await api('/nethernode', {method:'DELETE'});
      drawNetherNodeStatus(); toast('快速联机已关闭。'); }
    catch (error) { toast(error.message); }
    finally { netherNodeBusy = false; }
  });
  const running = ['连接中','房主','访客'].includes(netherNodeSnapshot?.phase);
  document.querySelectorAll('#nethernode-host-form button[type="submit"], #nethernode-join-form button[type="submit"]')
    .forEach(button => {
      const select = button.form?.elements.instanceId;
      button.disabled = !netherNodeSnapshot?.installed || !select?.value || running || netherNodeBusy;
    });
  const install = document.querySelector('#nethernode-install');
  if (install) install.hidden = Boolean(netherNodeSnapshot?.installed);
}

async function refreshNetherNodeStatus() {
  if (current !== 'rooms' || netherNodeBusy) return;
  try {
    const hadPending = Boolean(netherNodeSnapshot?.pendingFriend);
    netherNodeSnapshot = await api('/nethernode');
    drawNetherNodeStatus();
    // 房主切到自建中继标签时，也不能把新访客的审批请求悄悄藏起来。
    if (netherNodeSnapshot.pendingFriend && !hadPending && roomMode !== 'quick') {
      setRoomMode('quick');
      toast('有访客申请加入，请决定是否允许。');
    }
  }
  catch (error) { netherNodeSnapshot = null; toast(error.message); }
}

function setRoomMode(mode) {
  roomMode = mode === 'relay' ? 'relay' : 'quick';
  localStorage.setItem('thl-room-mode', roomMode);
  document.querySelectorAll('[data-room-mode]').forEach(button => {
    const active = button.dataset.roomMode === roomMode;
    button.classList.toggle('active', active);
    button.setAttribute('aria-pressed', String(active));
  });
  document.querySelector('#nethernode-panel').hidden = roomMode !== 'quick';
  document.querySelector('#thl-room-panel').hidden = roomMode !== 'relay';
  if (roomMode === 'quick') refreshNetherNodeStatus();
  else refreshRoomStatus();
}

function renderRooms(page) {
  page.innerHTML = `<div class="page-heading"><h1>联机</h1>
    <p>房主先在游戏中“对局域网开放”，再创建房间。</p></div>
    <div class="segmented room-mode-switch" aria-label="联机方式">
      <button type="button" class="segment" data-room-mode="quick">快速联机</button>
      <button type="button" class="segment" data-room-mode="relay">THL 自建中继</button></div>
    <section class="room-panel" id="nethernode-panel">
      <div class="card glass nethernode-heading"><div><h2>netherNode 快速联机</h2>
        <p>第三方开源工具 · v1.2.3 · GPL-3.0</p></div>
        <a class="link" href="https://github.com/TechPsychotic/netherNode" target="_blank"
          rel="noopener noreferrer">GitHub 项目 ↗</a></div>
      <div id="nethernode-status">${netherNodeStatusMarkup(netherNodeSnapshot)}</div>
      <div id="nethernode-install" class="card glass nethernode-install">
        <p>首次使用需要从官方 GitHub 下载并校验 netherNode。它作为独立程序运行，文件保存在启动器本机目录。</p>
        <button type="button" class="btn primary" id="nethernode-install-button">下载联机组件</button>
        <form id="nethernode-file-form" class="nethernode-file-form">
          <p>下载超时？可从 <a class="link" href="https://github.com/TechPsychotic/netherNode/releases/download/v1.2.3/netherNode-v1.2.3-windows-x64.zip" target="_blank" rel="noopener noreferrer">官方发布页</a>手动获取 Windows x64 ZIP，再导入校验。</p>
          <input class="input" type="file" name="file" accept=".zip,application/zip" aria-label="选择 netherNode 官方 ZIP" required>
          <button type="submit" class="btn secondary">导入官方 ZIP</button>
        </form></div>
      <div class="room-grid">
        <section class="card glass room-card"><h2>创建房间</h2>
          <form id="nethernode-host-form" class="room-form">
            <label class="field-label">已下载版本<select class="select" name="instanceId" required></select></label>
            <button type="submit" class="btn primary" disabled>创建房间</button>
            <details class="room-port-override"><summary>无法识别局域网端口？</summary>
              <label class="field-label">游戏显示的端口<input class="input" name="port" type="number"
                min="1" max="65535" inputmode="numeric" placeholder="例如 54321"></label></details>
          </form></section>
        <section class="card glass room-card"><h2>加入房间</h2>
          <form id="nethernode-join-form" class="room-form">
            <label class="field-label">已下载版本<select class="select" name="instanceId" required></select></label>
            <label class="field-label">好友的加入代码<input class="input" name="code" autocomplete="off"
              spellcheck="false" required placeholder="输入房主发来的代码"></label>
            <button type="submit" class="btn primary" disabled>加入房间</button>
          </form></section></div>
      <p class="quiet-note nethernode-note">知道加入代码仍需房主逐次批准。双方还需使用相同游戏版本、加载器和必要模组；本模式不会验证 Minecraft 正版资格。</p>
    </section>
    <section class="room-panel" id="thl-room-panel">
    <div id="room-status">${roomStatusMarkup(roomSnapshot)}</div>
    <div class="room-grid">
      <section class="card glass room-card"><h2>创建房间</h2>
        <form id="room-create-form" class="room-form">
          <label class="field-label">已下载版本<select class="select" name="instanceId" required></select></label>
          <button class="btn primary" type="submit">创建房间</button>
          <details class="room-port-override"><summary>无法识别局域网端口？</summary>
            <label class="field-label">手动填写游戏显示的端口<input class="input" name="port" type="number"
              min="1" max="65535" inputmode="numeric" placeholder="例如 54321"></label>
          </details>
        </form></section>
      <section class="card glass room-card"><h2>加入房间</h2>
        <form id="room-join-form" class="room-form">
          <label class="field-label">已下载版本<select class="select" name="instanceId" required></select></label>
          <label class="field-label">房间号<input class="input" name="code" autocomplete="off" required></label>
          <label class="field-label">邀请密钥<input class="input" name="inviteKey" autocomplete="off" required></label>
          <button class="btn primary" type="submit">加入房间</button>
        </form></section>
    </div>
    <details class="card glass room-config"><summary>中继服务设置</summary>
      <p class="quiet-note">跨网络联机需要可访问的 HTTPS 中继。房主需填写创建密钥；访客只需填写相同的中继地址。</p>
      <form id="room-config-form" class="room-config-form">
        <label class="field-label">中继地址<input class="input" name="relayUrl" type="url"
          placeholder="https://relay.example.com" spellcheck="false"></label>
        <label class="field-label">创建密钥（仅房主）<input class="input" name="createKey"
          type="password" autocomplete="new-password" placeholder="留空保持当前密钥"></label>
        <button class="btn secondary" type="submit">保存中继地址</button>
      </form>
      <button type="button" id="room-clear-key" class="link room-clear-key">清除本机创建密钥</button>
      <p class="quiet-note">创建密钥由自建中继的管理员设置，访客无需填写；它与邀请密钥用途不同。</p>
      <p class="quiet-note">房间号仅用于查找，不能代替邀请密钥。关闭世界或联机后，邀请即失效。</p>
    </details></section>`;
  page.querySelectorAll('[data-room-mode]').forEach(button =>
    button.addEventListener('click', () => setRoomMode(button.dataset.roomMode)));
  setRoomMode(roomMode);
  page.querySelector('#nethernode-install-button').addEventListener('click', async event => {
    if (netherNodeBusy) return;
    netherNodeBusy = true;
    const button = event.currentTarget;
    button.disabled = true;
    button.textContent = '从 GitHub 下载并校验中…';
    try { netherNodeSnapshot = await api('/nethernode/install', {method:'POST'});
      drawNetherNodeStatus(); toast('联机组件已安装。'); }
    catch (error) { toast(error.message); button.disabled = false; }
    finally { netherNodeBusy = false; button.textContent = '下载联机组件'; drawNetherNodeStatus(); }
  });
  page.querySelector('#nethernode-file-form').addEventListener('submit', async event => {
    event.preventDefault();
    if (netherNodeBusy) return;
    const form = event.currentTarget;
    const file = form.elements.file.files[0];
    if (!file) return;
    if (file.size > 64 * 1024 * 1024) { toast('ZIP 文件超过 64 MB。'); return; }
    netherNodeBusy = true;
    const button = form.querySelector('button[type="submit"]');
    button.disabled = true;
    button.textContent = '正在校验 ZIP…';
    try {
      const body = new FormData();
      body.append('file', file);
      const response = await fetch('/api/nethernode/install-file', {method:'POST', body});
      const result = await response.json().catch(() => null);
      if (!response.ok) throw Error(result?.error || result?.detail || `导入失败 (${response.status})`);
      netherNodeSnapshot = result;
      drawNetherNodeStatus();
      toast('联机组件已通过 SHA-256 校验。');
    } catch (error) { toast(error.message); }
    finally { netherNodeBusy = false; button.textContent = '导入官方 ZIP'; drawNetherNodeStatus(); }
  });
  page.querySelector('#nethernode-host-form').addEventListener('submit', async event => {
    event.preventDefault();
    if (netherNodeBusy) return;
    netherNodeBusy = true;
    const button = event.currentTarget.querySelector('button[type="submit"]');
    button.disabled = true;
    try {
      netherNodeSnapshot = await api('/nethernode/host', {method:'POST', body:JSON.stringify({
        instanceId:event.currentTarget.elements.instanceId.value,
        port:Number(event.currentTarget.elements.port.value)
      })});
      drawNetherNodeStatus();
      toast('已开始建房；收到加入请求时请在此批准。');
    } catch (error) { toast(error.message); }
    finally { netherNodeBusy = false; drawNetherNodeStatus(); }
  });
  page.querySelector('#nethernode-join-form').addEventListener('submit', async event => {
    event.preventDefault();
    if (netherNodeBusy) return;
    netherNodeBusy = true;
    const button = event.currentTarget.querySelector('button[type="submit"]');
    button.disabled = true;
    try {
      netherNodeSnapshot = await api('/nethernode/join', {method:'POST', body:JSON.stringify({
        instanceId:event.currentTarget.elements.instanceId.value,
        code:event.currentTarget.elements.code.value.trim()
      })});
      drawNetherNodeStatus();
      toast('已提交加入请求；等待房主批准和本机游戏地址。');
    } catch (error) { toast(error.message); }
    finally { netherNodeBusy = false; drawNetherNodeStatus(); }
  });
  drawRoomStatus();
  loadRoomPage();
  page.querySelector('#room-config-form').addEventListener('submit', async event => {
    event.preventDefault();
    if (roomRequestBusy) return;
    roomRequestBusy = true;
    const button = event.currentTarget.querySelector('button');
    button.disabled = true;
    try {
      roomSnapshot = await api('/rooms/config', {method:'PUT', body:JSON.stringify({
        relayUrl:event.currentTarget.elements.relayUrl.value.trim(),
        createKey:event.currentTarget.elements.createKey.value || null
      })});
      event.currentTarget.elements.createKey.value = '';
      drawRoomStatus();
      toast('联机配置已保存。');
    } catch (error) { toast(error.message); }
    finally { button.disabled = false; roomRequestBusy = false; }
  });
  page.querySelector('#room-clear-key').addEventListener('click', async () => {
    if (roomRequestBusy) return;
    roomRequestBusy = true;
    try {
      roomSnapshot = await api('/rooms/config', {method:'PUT', body:JSON.stringify({
        relayUrl:document.querySelector('#room-config-form input[name="relayUrl"]').value.trim(),
        createKey:''
      })});
      drawRoomStatus();
      toast('本机创建密钥已清除。');
    } catch (error) { toast(error.message); }
    finally { roomRequestBusy = false; }
  });
  page.querySelector('#room-create-form').addEventListener('submit', async event => {
    event.preventDefault();
    if (roomRequestBusy) return;
    roomRequestBusy = true;
    const button = event.currentTarget.querySelector('button');
    button.disabled = true;
    try {
      roomSnapshot = await api('/rooms', {method:'POST', body:JSON.stringify({
        instanceId:event.currentTarget.elements.instanceId.value,
        port:Number(event.currentTarget.elements.port.value)
      })});
      drawRoomStatus();
      toast('房间已创建，请分别发送房间号和邀请密钥。');
    } catch (error) { toast(error.message); }
    finally { button.disabled = false; roomRequestBusy = false; }
  });
  page.querySelector('#room-join-form').addEventListener('submit', async event => {
    event.preventDefault();
    if (roomRequestBusy) return;
    roomRequestBusy = true;
    const button = event.currentTarget.querySelector('button');
    button.disabled = true;
    try {
      roomSnapshot = await api('/rooms/join', {method:'POST', body:JSON.stringify({
        instanceId:event.currentTarget.elements.instanceId.value,
        code:event.currentTarget.elements.code.value.trim(),
        inviteKey:event.currentTarget.elements.inviteKey.value.trim()
      })});
      drawRoomStatus();
      toast('本机连接入口已就绪，请在 Minecraft 多人游戏中输入该地址。');
    } catch (error) { toast(error.message); }
    finally { button.disabled = false; roomRequestBusy = false; }
  });
}

async function loadRoomPage() {
  try {
    const [status, thirdParty, installed] = await Promise.all([
      api('/rooms'), api('/nethernode'), api('/instances')
    ]);
    if (current !== 'rooms') return;
    roomSnapshot = status;
    netherNodeSnapshot = thirdParty;
    // 重开页面时优先显示仍在运行的会话，避免把活跃房间藏在另一个标签后。
    if (['房主','访客'].includes(status.phase)) roomMode = 'relay';
    else if (['连接中','房主','访客'].includes(thirdParty.phase)) roomMode = 'quick';
    setRoomMode(roomMode);
    // 第一次使用时展开必需的配置；配置完成后收起，日常操作只显示建房和加入。
    const config = document.querySelector('.room-config');
    if (config && !config.dataset.initialized) {
      config.open = !status.relayConfigured;
      config.dataset.initialized = 'true';
    }
    const markup = roomInstanceOptions(installed);
    document.querySelectorAll('#room-create-form select[name="instanceId"], #room-join-form select[name="instanceId"], #nethernode-host-form select[name="instanceId"], #nethernode-join-form select[name="instanceId"]')
      .forEach(select => { select.innerHTML = markup; });
    document.querySelectorAll('#room-create-form button[type="submit"], #room-join-form button[type="submit"]')
      .forEach(button => { button.disabled = !installed.some(item => item.state === '已安装'); });
    const input = document.querySelector('#room-config-form input[name="relayUrl"]');
    if (input && document.activeElement !== input) input.value = status.relayUrl || '';
    drawRoomStatus();
    drawNetherNodeStatus();
  } catch (error) { toast(error.message); }
}

setInterval(refreshRoomStatus, 5000);
setInterval(refreshNetherNodeStatus, 2500);
