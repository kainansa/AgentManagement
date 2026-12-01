let state = {
  projects: [],
  batches: [],
  tasks: [],
  templates: [],
  agents: [],
  remote: {},
  quotaEvents: [],
  selectedProjectId: null,
  selectedBatchId: null
};

async function api(url, method = 'GET', body = null) {
  const opts = { method, headers: { 'Content-Type': 'application/json' } };
  if (body !== null) opts.body = JSON.stringify(body);
  const res = await fetch(url, opts);
  if (!res.ok) throw new Error(await res.text());
  return res.json();
}

async function loadState() {
  const data = await api('/api/state');
  state = { ...state, ...data };

  if (!state.selectedProjectId && state.projects.length) {
    state.selectedProjectId = state.projects[0].id;
  }
  if (!state.selectedBatchId && state.batches.length) {
    state.selectedBatchId = state.batches[0].id;
  }

  renderTopBar();
  renderQueueTab();
  renderKanban();
  renderTestTable();
  renderHandoffAndGit();
  renderSettings();
}

function connectSSE() {
  const ind = document.getElementById('liveIndicator');
  const es = new EventSource('/api/events');
  es.onopen = () => {
    ind.textContent = '● Live SSE đang kết nối';
    ind.style.color = '#059669';
  };
  es.onmessage = () => {
    loadState().catch(console.error);
  };
  es.onerror = () => {
    ind.textContent = '○ Mất kết nối SSE, đang thử lại...';
    ind.style.color = '#b45309';
  };
}

function switchTab(tabName) {
  document.querySelectorAll('.tab-btn').forEach(b => b.classList.toggle('active', b.dataset.tab === tabName));
  document.querySelectorAll('.tab-panel').forEach(p => p.classList.add('hidden'));
  document.getElementById(`tab-${tabName}`).classList.remove('hidden');
  if (tabName === 'handoff') loadHandoffContent();
}

function getBatchTasks() {
  return state.tasks
    .filter(t => t.batchId === state.selectedBatchId)
    .sort((a, b) => a.orderIndex - b.orderIndex || a.id - b.id);
}

function renderTopBar() {
  const pSel = document.getElementById('projectSelect');
  pSel.innerHTML = state.projects.map(p => `<option value="${p.id}" ${p.id === state.selectedProjectId ? 'selected' : ''}>📁 ${esc(p.name)}</option>`).join('');
  pSel.onchange = () => {
    state.selectedProjectId = Number(pSel.value);
    const firstBatch = state.batches.find(b => b.projectId === state.selectedProjectId);
    if (firstBatch) state.selectedBatchId = firstBatch.id;
    loadState();
  };

  const projBatches = state.batches.filter(b => b.projectId === state.selectedProjectId);
  const bList = projBatches.length ? projBatches : state.batches;
  if (!bList.some(b => b.id === state.selectedBatchId) && bList.length) {
    state.selectedBatchId = bList[0].id;
  }
  const bSel = document.getElementById('batchSelect');
  bSel.innerHTML = bList.map(b => `<option value="${b.id}" ${b.id === state.selectedBatchId ? 'selected' : ''}>⚡ ${esc(b.title)} (${b.status})</option>`).join('');
  bSel.onchange = () => { state.selectedBatchId = Number(bSel.value); loadState(); };

  const activeBatch = state.batches.find(b => b.id === state.selectedBatchId);
  const badge = document.getElementById('batchStatusBadge');
  if (activeBatch) {
    badge.textContent = activeBatch.status;
    badge.className = `badge badge-${activeBatch.status}`;
    document.getElementById('batchFailover').value = activeBatch.failoverChain || '';
    document.getElementById('batchQuotaMins').value = activeBatch.quotaWaitMinutes || 300;
  }

  document.getElementById('btnExportMd').href = `/api/export/markdown?batchId=${state.selectedBatchId || ''}`;
  document.getElementById('btnExportCsv').href = `/api/export/csv?batchId=${state.selectedBatchId || ''}`;
}

// 5h Quota Countdown ticker
setInterval(() => {
  const pill = document.getElementById('quotaCountdown');
  const activeBatch = state.batches.find(b => b.id === state.selectedBatchId);
  if (activeBatch && activeBatch.status === 'Waiting_Quota' && activeBatch.quotaResumeAt) {
    const diff = new Date(activeBatch.quotaResumeAt).getTime() - Date.now();
    if (diff > 0) {
      const h = String(Math.floor(diff / 3600000)).padStart(2, '0');
      const m = String(Math.floor((diff % 3600000) / 60000)).padStart(2, '0');
      const s = String(Math.floor((diff % 60000) / 1000)).padStart(2, '0');
      pill.textContent = `⏳ Quota 5h: ${h}:${m}:${s}`;
      pill.classList.remove('hidden');
      return;
    }
  }
  pill.classList.add('hidden');
}, 1000);

async function startBatch() {
  if (!state.selectedBatchId) return;
  await api(`/api/batches/${state.selectedBatchId}/start`, 'POST', {
    failoverChain: document.getElementById('batchFailover').value,
    quotaWaitMinutes: Number(document.getElementById('batchQuotaMins').value) || 300
  });
  await loadState();
}

async function pauseBatch() {
  if (!state.selectedBatchId) return;
  await api(`/api/batches/${state.selectedBatchId}/pause`, 'POST');
  await loadState();
}

const AGENT_MODELS = {
  'antigravity': ['flash', 'flash_lite', 'pro'],
  'claude-cli': ['sonnet', 'opus', 'haiku'],
  'gemini-cli': ['gemini-3.8-flash', 'gemini-3.8-pro'],
  'direct-api': ['gemini-3.8-flash', 'gemini-3.8-pro', 'gpt-4o', 'gpt-4o-mini', 'o3-mini', 'claude-sonnet-4-20250514', 'claude-3-5-haiku-latest'],
  'manual-bridge': ['cursor', 'windsurf', 'copilot']
};

const DIRECT_API_PRESETS = {
  'gemini': { label: 'Google Gemini (Miễn phí/API)', endpoint: 'https://generativelanguage.googleapis.com/v1beta/openai/chat/completions', models: ['gemini-3.8-flash', 'gemini-3.8-pro'] },
  'openai': { label: 'OpenAI (ChatGPT)', endpoint: 'https://api.openai.com/v1/chat/completions', models: ['gpt-4o', 'gpt-4o-mini', 'o3-mini'] },
  'anthropic': { label: 'Anthropic (Claude)', endpoint: 'https://api.anthropic.com/v1/messages', models: ['claude-sonnet-4-20250514', 'claude-3-5-haiku-latest'] },
  'ollama': { label: 'Ollama (Local)', endpoint: 'http://127.0.0.1:11434/v1/chat/completions', models: ['qwen2.5-coder:7b', 'llama3.1', 'deepseek-r1'] }
};

function getModelsForAgent(agentKey, currentModel) {
  const base = AGENT_MODELS[agentKey] || ['default'];
  return currentModel && !base.includes(currentModel) ? [currentModel, ...base] : base;
}

function syncModelDropdown(agentSelectId, modelSelectId) {
  const agentKey = document.getElementById(agentSelectId).value;
  const agentCfg = state.agents.find(a => a.key === agentKey);
  const models = getModelsForAgent(agentKey, agentCfg?.defaultModel);
  const sel = document.getElementById(modelSelectId);
  const preferred = agentCfg?.defaultModel || models[0];
  sel.innerHTML = models.map(m => `<option value="${esc(m)}" ${m === preferred ? 'selected' : ''}>${esc(m)}</option>`).join('');
}

function applyDirectApiPreset(presetKey) {
  const p = DIRECT_API_PRESETS[presetKey];
  if (!p) return;
  document.getElementById('ag-ep-direct-api').value = p.endpoint;
  const mdSel = document.getElementById('ag-md-direct-api');
  mdSel.innerHTML = p.models.map(m => `<option value="${esc(m)}">${esc(m)}</option>`).join('');
}

function renderQueueTab() {
  const tplSel = document.getElementById('templateSelect');
  tplSel.innerHTML = `<option value="">-- Chọn mẫu prompt --</option>` +
    state.templates.map(t => `<option value="${t.id}">[${esc(t.category)}] ${esc(t.name)}</option>`).join('');

  const agentOptions = state.agents.map(a => `<option value="${a.key}">${esc(a.displayName)}</option>`).join('');
  document.getElementById('newTaskAgent').innerHTML = agentOptions;
  document.getElementById('bulkAgent').innerHTML = agentOptions;
  syncModelDropdown('newTaskAgent', 'newTaskModel');
  syncModelDropdown('bulkAgent', 'bulkModel');

  const tasks = getBatchTasks();
  const listEl = document.getElementById('queueList');
  if (!tasks.length) {
    listEl.innerHTML = `<div class="glass-subtle" style="padding:20px;text-align:center;color:var(--text-muted);">Chưa có câu lệnh nào trong hàng đợi. Hãy thêm lệnh hoặc dùng Nhập Hàng Loạt!</div>`;
    return;
  }

  listEl.innerHTML = tasks.map((t, idx) => `
    <div class="glass-subtle task-row">
      <div style="flex:1;min-width:0;">
        <div class="flex-row">
          <strong>#${t.id}</strong>
          <span style="font-weight:600;">${esc(t.title)}</span>
          <span class="badge badge-${t.status}">${t.status}</span>
          <span class="badge badge-None">${esc(t.activeAgent || t.preferredAgent)}</span>
          ${t.requireApproval ? '<span class="badge badge-Waiting_Approval">Cần duyệt</span>' : ''}
        </div>
        <div style="font-size:12px;color:var(--text-muted);margin-top:4px;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;">
          ${esc(t.prompt)}
        </div>
      </div>
      <div class="flex-row">
        <button class="btn btn-sm" onclick="moveTask(${idx}, -1)" title="Lên">↑</button>
        <button class="btn btn-sm" onclick="moveTask(${idx}, 1)" title="Xuống">↓</button>
        ${(t.status === 'Running' || t.status === 'Verifying') ? `<button class="btn btn-danger btn-sm" onclick="resetTask(${t.id})">⏹ Dừng / Reset</button>` : ''}
        ${t.status === 'Waiting_Approval' ? `<button class="btn btn-success btn-sm" onclick="approveTask(${t.id})">✓ Duyệt</button>` : ''}
        ${t.status === 'Waiting_Manual' ? `<button class="btn btn-success btn-sm" onclick="manualDone(${t.id})">✓ Đã xong (IDE)</button>` : ''}
        ${(t.status === 'Blocked' || t.status === 'Failed') ? `<button class="btn btn-primary btn-sm" onclick="retryTask(${t.id})">↻ Retry</button>` : ''}
        <button class="btn btn-sm" onclick="openInspector(${t.id})">🔍</button>
        <button class="btn btn-danger btn-sm" onclick="deleteTask(${t.id})">✕</button>
      </div>
    </div>
  `).join('');
}

function applyTemplate() {
  const id = Number(document.getElementById('templateSelect').value);
  const tpl = state.templates.find(t => t.id === id);
  if (!tpl) return;
  document.getElementById('newTaskTitle').value = tpl.name;
  document.getElementById('newTaskPrompt').value = tpl.content;
  document.getElementById('newTaskVerify').value = tpl.defaultVerifyCmd || '';
}

async function addSingleTask() {
  const title = document.getElementById('newTaskTitle').value.trim();
  const prompt = document.getElementById('newTaskPrompt').value.trim();
  if (!prompt) return alert('Vui lòng nhập nội dung câu lệnh!');
  const dep = document.getElementById('newTaskDep').value;

  await api('/api/tasks', 'POST', {
    batchId: state.selectedBatchId,
    title: title || prompt.slice(0, 50),
    prompt,
    preferredAgent: document.getElementById('newTaskAgent').value,
    model: document.getElementById('newTaskModel').value || 'flash',
    verifyCmd: document.getElementById('newTaskVerify').value,
    dependsOnTaskId: dep ? Number(dep) : null,
    requireApproval: document.getElementById('newTaskApproval').checked
  });

  document.getElementById('newTaskTitle').value = '';
  document.getElementById('newTaskPrompt').value = '';
  await loadState();
}

async function moveTask(idx, delta) {
  const tasks = getBatchTasks();
  const target = idx + delta;
  if (target < 0 || target >= tasks.length) return;
  const ids = tasks.map(t => t.id);
  [ids[idx], ids[target]] = [ids[target], ids[idx]];
  await api('/api/tasks/reorder', 'POST', { taskIds: ids });
  await loadState();
}

async function approveTask(id) { await api(`/api/tasks/${id}/approve`, 'POST'); await loadState(); }
async function manualDone(id) { await api(`/api/tasks/${id}/manual-done`, 'POST'); await loadState(); }
async function retryTask(id) { await api(`/api/tasks/${id}/retry`, 'POST'); await loadState(); }
async function resetTask(id) { await api(`/api/tasks/${id}/reset`, 'POST'); await loadState(); }
async function skipTask(id) { await api(`/api/tasks/${id}/skip`, 'POST'); await loadState(); }
async function deleteTask(id) { await api(`/api/tasks/${id}`, 'DELETE'); await loadState(); }

function openBulkModal() { document.getElementById('bulkModal').classList.add('open'); }
function closeModal(id) { document.getElementById(id).classList.remove('open'); }

async function submitBulkImport() {
  const rawText = document.getElementById('bulkText').value.trim();
  if (!rawText) return;
  await api('/api/tasks/bulk', 'POST', {
    batchId: state.selectedBatchId,
    rawText,
    separator: '---',
    preferredAgent: document.getElementById('bulkAgent').value,
    model: document.getElementById('bulkModel').value,
    verifyCmd: document.getElementById('bulkVerify').value,
    requireApproval: false
  });
  document.getElementById('bulkText').value = '';
  closeModal('bulkModal');
  await loadState();
}

// --- TAB 2: Kanban ---
function renderKanban() {
  const tasks = getBatchTasks();
  const cols = [
    { key: 'Queued', label: '📥 Hàng Chờ', match: s => s === 'Queued' },
    { key: 'Running', label: '⚡ Đang Chạy / Verify', match: s => s === 'Running' || s === 'Verifying' },
    { key: 'Waiting', label: '⏳ Chờ Quota / Duyệt', match: s => s.startsWith('Waiting_') },
    { key: 'Done', label: '✅ Hoàn Thành', match: s => s === 'Done' },
    { key: 'Blocked', label: '❌ Lỗi / Blocked / Skip', match: s => s === 'Blocked' || s === 'Failed' || s === 'Skipped' }
  ];

  document.getElementById('kanbanBoard').innerHTML = cols.map(c => {
    const items = tasks.filter(t => c.match(t.status));
    return `
      <div class="glass-subtle kanban-col">
        <h3><span>${c.label}</span><span>${items.length}</span></h3>
        ${items.map(t => `
          <div class="kanban-card" onclick="openInspector(${t.id})">
            <div class="flex-row" style="justify-content:space-between;">
              <strong style="font-size:12px;color:#0284c7;">#${t.id}</strong>
              <span class="badge badge-${t.status}">${t.status}</span>
            </div>
            <div style="font-weight:600;font-size:13px;margin-top:6px;">${esc(t.title)}</div>
            <div style="font-size:11.5px;color:var(--text-muted);margin-top:6px;">
              🤖 ${esc(t.activeAgent || t.preferredAgent)} • Verify: <b>${t.verifyStatus}</b>
            </div>
          </div>
        `).join('')}
      </div>
    `;
  }).join('');
}

// --- TAB 3: Test Table ---
function renderTestTable() {
  const filter = document.getElementById('filterStatus').value;
  const tasks = getBatchTasks().filter(t => !filter || t.status === filter);
  const tbody = document.getElementById('testTableBody');
  tbody.innerHTML = tasks.map(t => `
    <tr>
      <td><strong>#${t.id}</strong></td>
      <td>${esc(t.title)}</td>
      <td>${esc(t.activeAgent || t.preferredAgent)} <small style="color:var(--text-muted)">(${esc(t.model)})</small></td>
      <td><span class="badge badge-${t.status}">${t.status}</span></td>
      <td><span class="badge badge-${t.verifyStatus}">${t.verifyStatus}</span></td>
      <td>${t.retryCount}/${t.maxRetries}</td>
      <td>${t.durationMs ? (t.durationMs / 1000).toFixed(1) + 's' : '-'}</td>
      <td style="max-width:260px;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;">
        ${esc(t.lastError || t.lastSummary || '-')}
      </td>
      <td>
        <button class="btn btn-sm" onclick="openInspector(${t.id})">Chi tiết</button>
      </td>
    </tr>
  `).join('');
}

// --- Inspector ---
async function openInspector(taskId) {
  const t = state.tasks.find(x => x.id === taskId);
  if (!t) return;
  const runs = await api(`/api/tasks/${taskId}/runs`);
  const latestRun = runs[0] || {};

  document.getElementById('inspTitle').textContent = `Task #${t.id}: ${t.title}`;
  document.getElementById('inspMeta').innerHTML = `
    <span class="badge badge-${t.status}">${t.status}</span>
    <span class="badge badge-${t.verifyStatus}">Verify: ${t.verifyStatus}</span>
    <span class="badge badge-None">Agent: ${esc(t.activeAgent || t.preferredAgent)}</span>
    ${t.lastGitCommit ? `<span class="badge badge-Done">Git: ${t.lastGitCommit}</span>` : ''}
  `;

  document.getElementById('inspActions').innerHTML = `
    <button class="btn btn-primary btn-sm" onclick="retryTask(${t.id});closeModal('inspectorModal')">🔄 Chạy lại (Retry)</button>
    <button class="btn btn-sm" onclick="skipTask(${t.id});closeModal('inspectorModal')">⏭️ Bỏ qua</button>
    ${t.status === 'Waiting_Approval' ? `<button class="btn btn-success btn-sm" onclick="approveTask(${t.id});closeModal('inspectorModal')">✅ Duyệt</button>` : ''}
    ${t.status === 'Waiting_Manual' ? `<button class="btn btn-success btn-sm" onclick="manualDone(${t.id});closeModal('inspectorModal')">✅ Đánh dấu đã xong</button>` : ''}
    ${latestRun.gitCommitBefore ? `<button class="btn btn-danger btn-sm" onclick="rollbackCommit('${latestRun.gitCommitBefore}')">⏪ Rollback về ${latestRun.gitCommitBefore}</button>` : ''}
  `;

  document.getElementById('inspPrompt').textContent = t.prompt || '';
  document.getElementById('inspSummary').textContent = t.lastSummary || '(Chưa có)';
  document.getElementById('inspError').textContent = t.lastError || latestRun.verifyOutput || '(Không có lỗi)';
  document.getElementById('inspDiff').textContent = latestRun.gitDiff || '(Không có thay đổi git)';
  document.getElementById('inspectorModal').classList.add('open');
}

// --- TAB 4: Handoff & Git ---
async function loadHandoffContent() {
  if (!state.selectedProjectId) return;
  const res = await api(`/api/handoff/${state.selectedProjectId}`);
  document.getElementById('handoffPathLabel').textContent = res.path;
  document.getElementById('handoffEditor').value = res.content || '';
}

async function saveHandoff() {
  if (!state.selectedProjectId) return;
  await api(`/api/handoff/${state.selectedProjectId}`, 'PUT', {
    content: document.getElementById('handoffEditor').value
  });
  alert('Đã lưu handoff.md!');
}

function renderHandoffAndGit() {
  const commits = getBatchTasks().filter(t => t.lastGitCommit);
  document.getElementById('gitCheckpointsList').innerHTML = commits.length
    ? commits.map(t => `
      <div class="glass-subtle task-row" style="padding:10px 12px;">
        <div><strong>${t.lastGitCommit}</strong> — Task #${t.id}: ${esc(t.title)}</div>
        <button class="btn btn-danger btn-sm" onclick="rollbackCommit('${t.lastGitCommit}')">⏪ Rollback</button>
      </div>
    `).join('')
    : '<p style="font-size:13px;color:var(--text-muted);">Chưa có Git checkpoint nào.</p>';

  document.getElementById('quotaEventsList').innerHTML = state.quotaEvents.length
    ? state.quotaEvents.map(q => `
      <div class="glass-subtle" style="padding:10px;margin-bottom:8px;font-size:12.5px;">
        <b>${esc(q.agentName)}</b> (Task #${q.affectedTaskId || '-'}) — Resume: ${new Date(q.resumeAt).toLocaleString()}
      </div>
    `).join('')
    : '<p style="font-size:13px;color:var(--text-muted);">Chưa ghi nhận lần chạm quota nào.</p>';
}

async function rollbackCommit(commitHash) {
  if (!confirm(`Bạn chắc chắn muốn git reset --hard về commit ${commitHash}?`)) return;
  const res = await api('/api/git/rollback', 'POST', { projectId: state.selectedProjectId, commitHash });
  alert(res.ok ? `Đã rollback về ${commitHash}` : `Lỗi: ${res.output}`);
  await loadState();
}

// --- TAB 5: Settings ---
function renderSettings() {
  const p = state.projects.find(x => x.id === state.selectedProjectId);
  if (p) {
    document.getElementById('projName').value = p.name;
    document.getElementById('projPath').value = p.workspacePath;
    document.getElementById('projVerify').value = p.verifyCmdDefault;
    document.getElementById('projHandoff').value = p.handoffMdPath;
    document.getElementById('projAgyId').value = p.antigravityProjectId || '';
    document.getElementById('projGitAuto').checked = p.gitAutoCheckpoint;
  }

  const r = state.remote || {};
  document.getElementById('tgEnabled').checked = !!r.telegramEnabled;
  document.getElementById('tgToken').value = r.telegramBotToken || '';
  document.getElementById('tgChatId').value = r.telegramAllowedChatId || '';
  document.getElementById('dcEnabled').checked = !!r.discordEnabled;
  document.getElementById('dcToken').value = r.discordBotToken || '';
  document.getElementById('dcChannelId').value = r.discordChannelId || '';
  document.getElementById('dcUserId').value = r.discordAllowedUserId || '';

  document.getElementById('agentConfigsList').innerHTML = state.agents.map(a => {
    const models = getModelsForAgent(a.key, a.defaultModel);
    const modelOpts = models.map(m => `<option value="${esc(m)}" ${m === a.defaultModel ? 'selected' : ''}>${esc(m)}</option>`).join('');
    const presetHtml = a.key === 'direct-api' ? `
      <div class="mt-1">
        <label>Chọn nhanh nhà cung cấp (tự điền Endpoint & Model)</label>
        <select onchange="applyDirectApiPreset(this.value)">
          <option value="">-- Chọn nhanh OpenAI / Gemini / Claude / Ollama --</option>
          ${Object.entries(DIRECT_API_PRESETS).map(([k, v]) => `<option value="${k}">${esc(v.label)}</option>`).join('')}
        </select>
      </div>` : '';

    return `
    <div class="glass-subtle" style="padding:12px;margin-bottom:12px;">
      <div class="flex-row" style="justify-content:space-between;">
        <strong>${esc(a.displayName)} <small style="color:var(--text-muted)">(${a.key})</small></strong>
        <label style="display:flex;align-items:center;gap:6px;margin:0;">
          <input type="checkbox" id="ag-en-${a.key}" ${a.enabled ? 'checked' : ''} style="width:auto;" /> Bật
        </label>
      </div>
      ${presetHtml}
      <div class="grid-2 mt-1" style="grid-template-columns:1fr 1fr;gap:8px;">
        <div><label>Endpoint / CLI Command</label><input id="ag-ep-${a.key}" value="${esc(a.endpointOrCommand)}" /></div>
        <div><label>API Key / CSRF Token</label><input id="ag-ak-${a.key}" type="password" value="${esc(a.apiKeyOrToken)}" /></div>
      </div>
      <div class="flex-row mt-1" style="justify-content:space-between;">
        <div style="width:210px;">
          <label>Default Model</label>
          <select id="ag-md-${a.key}">${modelOpts}</select>
        </div>
        <div class="flex-row" style="padding-top:16px;">
          ${a.key === 'direct-api' ? `<button class="btn btn-sm" onclick="fetchLiveModels()">🔄 Tải DS Model</button>` : ''}
          <button class="btn btn-sm" onclick="testAgent('${esc(a.key)}')">🔌 Test</button>
          <button class="btn btn-primary btn-sm" onclick="saveAgentByKey('${esc(a.key)}')">💾 Lưu</button>
        </div>
      </div>
    </div>
  `;
  }).join('');
}

async function pickTargetFile() {
  const proj = state.projects.find(p => p.id === state.selectedProjectId);
  const res = await api(`/api/ui/pick-file?initialDir=${encodeURIComponent(proj?.workspacePath || '')}`, 'POST');
  if (!res.path) return;
  const el = document.getElementById('newTaskPrompt');
  if (el.value.includes('{{target_file}}')) {
    el.value = el.value.replaceAll('{{target_file}}', res.path);
  } else {
    el.value = (el.value ? el.value + '\n' : '') + `Target file: ${res.path}`;
  }
}

async function pickWorkspaceFolder() {
  const res = await api('/api/ui/pick-folder', 'POST');
  if (res.path) {
    document.getElementById('projPath').value = res.path;
  }
}

async function createNewProject() {
  const res = await api('/api/ui/pick-folder', 'POST');
  const folder = res.path || prompt('Nhập đường dẫn thư mục dự án:');
  if (!folder) return;
  const name = folder.split(/[/\\]/).filter(Boolean).pop() || 'New Project';
  const created = await api('/api/projects', 'POST', {
    id: 0,
    name,
    workspacePath: folder,
    verifyCmdDefault: '',
    handoffMdPath: 'handoff.md',
    gitAutoCheckpoint: true
  });
  state.selectedProjectId = created.id;
  await loadState();
  alert(`Đã tạo Project "${created.name}"!`);
}

async function fetchAgyProjects() {
  const res = await api('/api/agents/antigravity/projects');
  if (!res.ok || !res.projects?.length) {
    return alert('❌ Không tìm thấy Project trên Antigravity: ' + (res.message || 'Hãy chắc chắn Antigravity đang chạy và đã lưu đúng Endpoint/Token.'));
  }
  const sel = document.getElementById('projAgySelect');
  sel.innerHTML = `<option value="">-- Chọn Project từ Antigravity (${res.projects.length}) --</option>` +
    res.projects.map(p => `<option value="${esc(p.projectId)}">${esc(p.sampleTitle)} (${esc(p.projectId)})</option>`).join('');
  sel.classList.remove('hidden');
}

async function saveProject() {
  await api('/api/projects', 'POST', {
    id: state.selectedProjectId || 0,
    name: document.getElementById('projName').value,
    workspacePath: document.getElementById('projPath').value,
    verifyCmdDefault: document.getElementById('projVerify').value,
    handoffMdPath: document.getElementById('projHandoff').value,
    antigravityProjectId: document.getElementById('projAgyId').value,
    gitAutoCheckpoint: document.getElementById('projGitAuto').checked
  });
  alert('Đã lưu cấu hình dự án!');
  await loadState();
}

async function saveAgentByKey(key, silent = false) {
  const a = state.agents.find(x => x.key === key);
  if (!a) return;
  await saveAgent(key, a.displayName, a.kind, silent);
}

async function saveAgent(key, displayName, kind, silent = false) {
  await api(`/api/agents/${key}`, 'PUT', {
    key,
    displayName,
    kind,
    enabled: document.getElementById(`ag-en-${key}`).checked,
    endpointOrCommand: document.getElementById(`ag-ep-${key}`).value,
    apiKeyOrToken: document.getElementById(`ag-ak-${key}`).value,
    defaultModel: document.getElementById(`ag-md-${key}`).value,
    extraJson: '{}'
  });
  if (!silent) {
    alert(`Đã lưu ${displayName}!`);
    await loadState();
  }
}

async function fetchLiveModels() {
  const endpoint = document.getElementById('ag-ep-direct-api').value;
  const apiKey = document.getElementById('ag-ak-direct-api').value;
  if (!apiKey) return alert('Vui lòng dán API Key trước khi tải danh sách Model!');
  const res = await api('/api/agents/direct-api/models', 'POST', { endpoint, apiKey });
  if (!res.ok || !res.models?.length) {
    return alert('❌ Không tải được danh sách model: ' + (res.message || 'Unknown error'));
  }
  AGENT_MODELS['direct-api'] = res.models;
  const mdSel = document.getElementById('ag-md-direct-api');
  mdSel.innerHTML = res.models.map(m => `<option value="${esc(m)}">${esc(m)}</option>`).join('');
  alert('✅ ' + res.message + ' Hãy chọn 1 model trong danh sách rồi bấm Test!');
}

async function testAgent(key) {
  const a = state.agents.find(x => x.key === key);
  if (a) {
    await saveAgent(key, a.displayName, a.kind, true);
  }
  const res = await api(`/api/agents/${key}/test`, 'POST');
  alert((res.ok ? '✅ ' : '❌ ') + res.message);
  await loadState();
}

function collectRemote() {
  return {
    telegramEnabled: document.getElementById('tgEnabled').checked,
    telegramBotToken: document.getElementById('tgToken').value,
    telegramAllowedChatId: document.getElementById('tgChatId').value,
    discordEnabled: document.getElementById('dcEnabled').checked,
    discordBotToken: document.getElementById('dcToken').value,
    discordChannelId: document.getElementById('dcChannelId').value,
    discordAllowedUserId: document.getElementById('dcUserId').value
  };
}

async function saveRemoteSettings() {
  await api('/api/remote', 'PUT', collectRemote());
  alert('Đã lưu cấu hình Telegram / Discord!');
}

async function testTelegram() {
  const res = await api('/api/remote/test-telegram', 'POST', collectRemote());
  alert((res.ok ? '✅ ' : '❌ ') + res.message);
}

async function testDiscord() {
  const res = await api('/api/remote/test-discord', 'POST', collectRemote());
  alert((res.ok ? '✅ ' : '❌ ') + res.message);
}

function esc(s) {
  return String(s ?? '')
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;')
    .replace(/'/g, '&#39;');
}

loadState();
connectSSE();
