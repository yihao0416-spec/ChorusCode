import {
  renderCliAvatarHtml,
  renderGroupClusterHtml,
  initAmbientVisuals,
  setVisualTheme,
  setParticleDensity,
  getVisualPrefs,
  getLastTurnMessages,
  createDispatchHubController,
  buildArchivedSummaryCardHtml
} from './visuals.js';
import { initWorkspace, agentCapabilities } from './workspace.js';
import { initReview } from './review.js';
import { initInbox } from './inbox.js';
import { createAgentSwitch } from './agent-switch.js';
import { createThinkingTrace, messageTools } from './thinking-trace.js';
import {
  REASONING_ORDER, encodeProviderModelRoute, isAntigravityAgent, isExecutableAgent,
  isModelProviderAgent as isModelProvider, normalizeEffortId,
  modelEffortKey, parseProviderModelRoute, resolveModelEfforts, savedModelEffort, splitModelEffortSuffix
} from './model-efforts.js';
import { createFailoverSettings } from './agent-failover.js';

let dispatchHub = null;

function jumpToTimelineMessage(msgId, highlight = 'jump-highlight') {
  const el = document.querySelector(`#timeline [data-msg-id="${CSS.escape(String(msgId))}"]`);
  if (!el) return;
  showReply(el);
  el.scrollIntoView({ behavior: 'smooth', block: 'center' });
  el.classList.remove(highlight);
  void el.offsetWidth;
  el.classList.add(highlight);
  setTimeout(() => el.classList.remove(highlight), 1800);
}

const roleStages = ['主持调度', '规划与设计', '开发与落地', '审查与验收'];
function defaultTeamRole(key, title, stage, defaultPrompt) {
  return {
    key, title, defaultHandle: key, stage, stageLabel: roleStages[stage],
    defaultPrompt, defaultIsModerator: stage === 0
  };
}

const DEFAULT_TEAM_ROLE_CATALOG = [
  defaultTeamRole('lead', '主持分工', 0,
    '负责理解需求、拆解步骤、按阶段调度团队成员推进，并汇总最终交付；不要直接大面积编写业务代码。先安排调研/设计或开发落地，待实现完成后再安排审查与测试；全部验收完成后在末尾写 <<<DONE>>>。'),
  defaultTeamRole('pm', '产品需求', 1,
    '负责澄清用户场景、需求边界、验收标准与交互流程，输出简洁明确的需求清单与验收要点，便于设计与开发直接落地。'),
  defaultTeamRole('architect', '架构调研', 1,
    '先通读代码库与模块依赖，梳理影响面、数据流与潜在风险，输出清晰、低风险的技术实现方案与改动清单。'),
  defaultTeamRole('designer', 'UI / 交互设计', 1,
    '负责界面布局、视觉层级、交互流程与状态反馈设计，沿用项目整体设计风格，给出清晰可落地的布局与样式规范。'),
  defaultTeamRole('coder', '代码实现', 2,
    '专注按方案高质量编码实现与缺陷修复，保持代码简洁并与项目规范一致；完成后清晰列出改动文件、核心实现与自测结果，并交由下一阶段审查或汇报主持。'),
  defaultTeamRole('frontend', '前端开发', 2,
    '负责布局、排版、配色、视觉层级与交互反馈，兼顾响应式与可访问性；沿用项目设计风格，按约定与后端接口联调并在实际页面验证效果。'),
  defaultTeamRole('backend', '后端开发', 2,
    '负责业务规则、接口契约、数据模型与持久化实现；明确输入校验、错误处理、事务与并发边界，用测试验证核心逻辑并与前端联调。'),
  defaultTeamRole('devops', '运维部署', 2,
    '负责构建脚本、打包发布、CI/CD 流水线、环境配置与运行排障，确保变更可重复构建并安全上线。'),
  defaultTeamRole('reviewer', '代码审查', 3,
    '专注审查实际已落盘的代码改动、边界条件、并发安全、架构合理性与构建测试；发现问题给出具体文件与修改建议并打回对应开发修改，验证通过后向主持汇报。'),
  defaultTeamRole('qa', '测试验证', 3,
    '编写或补全单元测试、集成测试与端到端回归测试，执行验证并排查边界问题；定位缺陷后明确反馈给对应开发修复，全部通过后向主持汇报。')
];

const DEFAULT_WS_CATEGORY_ID = 'default_projects';
const DEFAULT_WS_CATEGORY_NAME = '项目';

const state = {
  agents: [],
  presets: [],
  roleCatalog: DEFAULT_TEAM_ROLE_CATALOG.slice(),
  conversations: [],
  activeId: null,
  detail: null,
  eventSource: null,
  isRunning: false,
  createKind: 'group',
  heroMode: 'mention',
  heroWorkspace: '',
  heroUseWorktree: false,
  searchQuery: '',
  wsFilter: '',
  history: [],
  historyIdx: -1,
  pendingFiles: [],      // array of relative path strings
  pendingAttachments: [], // array of AttachmentRef from /api/attachments/image or /file
  pendingCheckpointId: null,
  activeArenaId: null,
  arenaPollTimer: null,
  terminalSessions: new Map(),
  termHistory: [],
  termHistIdx: -1,
  settings: {
    closeAction: 'ask',
    defaultWorkspace: '',
    recentWorkspaces: [],
    startupView: 'new',
    defaultGroupMode: 'mention',
    defaultMaxAutoHops: 3,
    maxReworkLoops: 2,
    defaultRequireStageApproval: false,
    defaultUseWorktree: false,
    accentGlow: true,
    compactMessages: false,
    sendOnEnter: true,
    showTrayNotifications: true,
    permissionPolicy: 'auto',
    notifyOnTurnComplete: true,
    autoInjectProjectRules: true,
    quickChatAgentIds: [],
    workspaceCategories: [{ id: DEFAULT_WS_CATEGORY_ID, name: DEFAULT_WS_CATEGORY_NAME, isDefault: true, collapsed: false, workspacePaths: [] }],
    reasoningEffort: 'auto',
    modelDefaultEfforts: {}
  },
  heroDirectEffort: '',
  recipes: [],
  editingRecipeId: null,
  heroSelectedTeamId: null,
  editingTeamId: null,
  teamEditorDirty: false,
  dirtyAgentIds: new Set(),
  draftRoom: null,
  userCollapsedDrawerInGroup: false,
  activeRuleFile: 'CHORUS.md',
  rulesCache: { chorusMdContent: '', agentsMdContent: '' },
  drawerWide: false,
  agentFilter: 'all',
  installAbortCtrl: null,
  systemInfo: { isDesktop: false, dataDir: '', dbPath: '', userProfileDir: '', version: '0.1.54' },
  updateState: null,
  mentionHero: { open: false, mode: 'mention', startIndex: -1, items: [], activeIdx: 0 },
  mentionDock: { open: false, mode: 'mention', startIndex: -1, items: [], activeIdx: 0 }
};

const $ = (id) => document.getElementById(id);

const MODE_LABELS = {
  'mention': '@点名协作',
  'broadcast': '全员并行',
  'round-robin': '顺序圆桌',
  'moderator': '主持人调度'
};
const MODE_ORDER = ['mention', 'broadcast', 'round-robin', 'moderator'];
const UNLIMITED_HOPS = -1;
const CUSTOM_HOPS_VALUE = '__custom__';
const MAX_HOPS_INPUT = 2147483647;
let pendingHopLimitSelect = null;
const PROVIDER_PROTOCOLS = [
  { id: 'openai-responses', label: 'OpenAI Responses' },
  { id: 'openai-completions', label: 'OpenAI Chat Completions' },
  { id: 'anthropic-messages', label: 'Anthropic Messages' },
  { id: 'gemini', label: 'Gemini API' }
];
const PROVIDER_PROTOCOL_LABELS = {
  'openai-responses': 'OpenAI Responses',
  'openai-completions': 'OpenAI Chat',
  'anthropic-messages': 'Anthropic Messages',
  gemini: 'Gemini API'
};

function getExecutableAgents() {
  return state.agents.filter(isExecutableAgent);
}

function requireExecutableAgents() {
  const usable = getExecutableAgents();
  if (usable.length) return usable;
  showToast('当前没有已安装并启用的本地智能体，请先在设置中安装或启用 CLI', 'error');
  openSettingsModal('agents');
  return null;
}

function getEnabledModelProviders() {
  return state.agents.filter((a) => isModelProvider(a) && a.enabled);
}

function normalizeProviderProtocol(protocol) {
  const raw = String(protocol || '').trim().toLowerCase();
  if (raw === 'openai-responses' || raw === 'responses') return 'openai-responses';
  if (raw === 'anthropic-messages' || raw === 'anthropic' || raw === 'claude' || raw === 'messages') return 'anthropic-messages';
  if (raw === 'gemini' || raw === 'google' || raw === 'google-gemini') return 'gemini';
  return 'openai-completions';
}

function providerProtocolLabel(protocol) {
  return PROVIDER_PROTOCOL_LABELS[normalizeProviderProtocol(protocol)];
}

function getSupportedProviderProtocolsForAgent(agent) {
  if (!agent || isModelProvider(agent)) return [];
  const id = String(agent.id || '').trim().toLowerCase();
  const driver = String(agent.driver || '');
  if (id === 'claude' || driver === 'Claude') return ['anthropic-messages'];
  if (id === 'codex' || driver === 'Codex') return ['openai-responses', 'openai-completions'];
  if (id === 'deepseek-harness') return ['openai-responses', 'openai-completions', 'anthropic-messages'];
  if (id === 'opencode' || driver === 'OpenCode') return ['openai-responses', 'openai-completions', 'anthropic-messages'];
  if (id === 'kimi') return ['openai-completions', 'openai-responses', 'anthropic-messages'];
  if (id === 'codebuddy') return ['anthropic-messages', 'openai-completions'];
  if (id === 'codely' || id === 'grok' || id === 'qoder' || id === 'qoder_cn' || id === 'qwen') return ['openai-completions', 'openai-responses'];
  if (id === 'gemini' || id === 'antigravity') return ['gemini'];
  if (id === 'copilot' || id === 'cursor') return [];
  return ['openai-completions', 'openai-responses', 'anthropic-messages'];
}

function getCompatibleProvidersForAgent(agent) {
  const supported = getSupportedProviderProtocolsForAgent(agent);
  if (!supported.length) return [];
  return getEnabledModelProviders().filter((p) => supported.includes(normalizeProviderProtocol(p.protocol)));
}

function getProviderModelIds(provider) {
  const list = [];
  const seen = new Set();
  const push = (id, label) => {
    const clean = String(id || '').trim();
    if (!clean) return;
    const key = clean.toLowerCase();
    if (seen.has(key)) return;
    seen.add(key);
    list.push({ id: clean, label: String(label || clean).trim() || clean });
  };
  if (Array.isArray(provider?.availableModels)) {
    for (const m of provider.availableModels) {
      if (typeof m === 'string') push(m, m);
      else if (m && (m.id || m.name)) push(m.id || m.name, m.label || m.displayName || m.name || m.id);
    }
  }
  if (provider?.defaultModel) push(provider.defaultModel, provider.defaultModel);
  if (provider?.cliDefaultModel) push(provider.cliDefaultModel, provider.cliDefaultModel);
  return list;
}

function getCompatibleCliNamesForProtocol(protocol) {
  const norm = normalizeProviderProtocol(protocol);
  const matching = state.agents
    .filter((a) => !isModelProvider(a) && getSupportedProviderProtocolsForAgent(a).includes(norm));
  matching.sort((a, b) => Number(!!(b.installed && b.enabled)) - Number(!!(a.installed && a.enabled)));
  return matching.map((a) => a.name);
}

function providerCompatRowHtml(protocol) {
  const names = getCompatibleCliNamesForProtocol(protocol);
  const pills = names.length
    ? names.map((name) => `<span class="provider-compat-pill">${escapeHtml(name)}</span>`).join('')
    : '<span class="rc-desc">暂无兼容 CLI</span>';
  return `<span class="rc-desc" style="font-size:11px;">可借用 CLI:</span>${pills}`;
}

function describeHopLimit(hops = 3) {
  const value = Number(hops);
  return !Number.isFinite(value) || value <= 0 ? '接力无限制' : `最多 ${value} 轮接力`;
}

function populateHopLimitOptions(select) {
  const isDefault = select.id === 'settingDefaultHops';
  for (let hop = 1; hop <= 10; hop++) {
    let label = `${hop} 轮接力`;
    if (isDefault && hop === 3) label += '（推荐）';
    select.add(new Option(label, String(hop), hop === 3, hop === 3));
  }
  select.add(new Option('自定义轮数…', CUSTOM_HOPS_VALUE));
}

function setHopLimitSelectValue(selectEl, hops) {
  const value = Number(hops);
  if (Number.isFinite(value) && value > 0) {
    const finite = Math.min(Math.trunc(value), MAX_HOPS_INPUT);
    let option = [...selectEl.options].find((opt) => opt.value === String(finite));
    if (!option) {
      option = new Option(`${finite} 轮接力`, String(finite));
      // 自定义轮数永远排在固定选项之后、“自定义轮数…”之前，并按数值升序排列。
      const nextOption = [...selectEl.options].find((opt) =>
        opt.value !== CUSTOM_HOPS_VALUE && opt.value !== '' && Number(opt.value) > finite
      );
      const customOption = [...selectEl.options].find((opt) => opt.value === CUSTOM_HOPS_VALUE);
      selectEl.add(option, nextOption || customOption || null);
    }
    option.hidden = false;
    selectEl.value = String(finite);
  } else {
    // 0 是用户输入的无限值；原生值 0 只通过“自定义轮数”输入产生，不在下拉中直接列出。
    let option = [...selectEl.options].find((opt) => opt.dataset.hopLimitUnlimited === 'true');
    if (!option) {
      option = new Option('无限轮数（0）', '0');
      option.dataset.hopLimitUnlimited = 'true';
      selectEl.add(option);
    }
    option.hidden = true;
    selectEl.value = '0';
  }
  syncCustomSelect(selectEl);
}

function setHopLimitCustomError(message) {
  const error = $('hopLimitCustomError');
  error.textContent = message;
  error.hidden = !message;
  $('hopLimitCustomInput').setAttribute('aria-invalid', String(!!message));
}

function openHopLimitCustom(selectEl) {
  pendingHopLimitSelect = selectEl;
  const input = $('hopLimitCustomInput');
  const current = Number(selectEl.value);
  input.value = current > 0 ? String(current) : '0';
  setHopLimitCustomError('');
  $('modalHopLimit').hidden = false;
  input.focus();
  input.select();
}

function confirmHopLimitCustom() {
  const selectEl = pendingHopLimitSelect;
  if (!selectEl) {
    $('modalHopLimit').hidden = true;
    return;
  }
  const input = $('hopLimitCustomInput');
  const raw = input.value.trim();
  if (!/^\d+$/.test(raw)) {
    setHopLimitCustomError('请输入 0 或正整数（0 表示无限轮数）');
    input.focus();
    return;
  }
  const parsed = Number(raw);
  if (!Number.isSafeInteger(parsed) || parsed > MAX_HOPS_INPUT) {
    setHopLimitCustomError(`轮数不能超过 ${MAX_HOPS_INPUT}`);
    input.focus();
    return;
  }
  const normalized = parsed === 0 ? UNLIMITED_HOPS : parsed;
  pendingHopLimitSelect = null;
  $('modalHopLimit').hidden = true;
  setHopLimitSelectValue(selectEl, normalized);
  selectEl.dispatchEvent(new Event('change', { bubbles: true }));
}

function bindHopLimitCustomControls() {
  const input = $('hopLimitCustomInput');
  input.addEventListener('input', () => setHopLimitCustomError(''));
  input.addEventListener('keydown', (e) => {
    if (isImeKey(e) || e.key !== 'Enter') return;
    e.preventDefault();
    confirmHopLimitCustom();
  });
  $('btnConfirmHopLimit').onclick = confirmHopLimitCustom;
}

const SLASH_COMMANDS = [
  { cmd: '/clear', desc: '清空所有成员 CLI 会话记忆（保留上方聊天记录）', kind: 'server' },
  { cmd: '/compact', desc: '压缩并摘要历史对话，重建轻量 CLI 上下文', kind: 'server' },
  { cmd: '/mode broadcast', desc: '切换为全员并行讨论模式', kind: 'server' },
  { cmd: '/mode mention', desc: '切换为 @点名协作模式', kind: 'server' },
  { cmd: '/mode round-robin', desc: '切换为顺序圆桌接力模式', kind: 'server' },
  { cmd: '/mode moderator', desc: '切换为主持人调度模式', kind: 'server' },
  { cmd: '/model ', desc: '切换本会话成员模型（如 /model claude-sonnet-4-5 或 /model default）', kind: 'fill' },
  { cmd: '/teams', desc: '管理团队并一键在当前工作区发起群聊', kind: 'ui' },
  { cmd: '/arena', desc: '打开双 Agent 并行竞速对比面板', kind: 'ui' },
  { cmd: '/summary', desc: '生成群聊总结 / PR 描述 / Commit 信息', kind: 'ui' },
  { cmd: '/handoff', desc: '将当前上下文交接给其他智能体', kind: 'ui' },
  { cmd: '/diff', desc: '打开 Git & Diff 审查面板', kind: 'ui' },
  { cmd: '/terminal', desc: '打开内置终端运行测试或命令', kind: 'ui' },
  { cmd: '/preview', desc: '打开本机端口探测与 Web 内嵌预览面板', kind: 'ui' },
  { cmd: '/rules', desc: '编辑项目共享规则 CHORUS.md / AGENTS.md', kind: 'ui' },
  { cmd: '/prompts', desc: '打开自定义 Prompt 配方库与模板导入导出', kind: 'ui' },
  { cmd: '/worktrees', desc: '审计并清理多智能体 Git Worktree 与冲突', kind: 'ui' },
  { cmd: '/search', desc: '全局全文检索所有群聊与历史消息', kind: 'ui' },
  { cmd: '/export', desc: '将当前对话导出为 Markdown 文件', kind: 'ui' }
];

function showToast(message, type = 'info') {
  const host = $('toastHost');
  const el = document.createElement('div');
  el.className = `toast-item ${type}`;
  el.textContent = message;
  host.appendChild(el);
  setTimeout(() => {
    el.style.opacity = '0';
    el.style.transition = 'opacity 0.18s ease';
    setTimeout(() => el.remove(), 200);
  }, 2500);
}

async function api(url, options = {}) {
  let res;
  try {
    res = await fetch(url, {
      ...options,
      headers: { 'Content-Type': 'application/json', ...(options.headers || {}) }
    });
  } catch (cause) {
    if (options.signal?.aborted || cause.name === 'AbortError') throw cause;
    const error = new Error('暂时无法连接本地服务，请稍后重试', { cause });
    if (!options.silent) showToast(error.message, 'error');
    error.reported = true;
    throw error;
  }
  if (!res.ok) {
    let msg = `请求失败 (${res.status})`;
    try {
      const data = await res.json();
      if (data.error || data.message) msg = data.error || data.message;
    } catch {}
    if (!options.silent) showToast(msg, 'error');
    const error = new Error(msg);
    error.reported = true;
    throw error;
  }
  if (res.status === 204) return null;
  return res.json();
}

function postJson(url, data, options) {
  const opts = options || {};
  const body = data === undefined
    ? opts.body
    : (typeof data === 'string' ? data : JSON.stringify(data));
  return api(url, { ...opts, method: 'POST', body });
}

async function deleteHistory(path) {
  const result = await api('/api/conversations/' + path, { method: 'DELETE' });
  if (result?.warning) showToast(result.warning, 'warning');
}

function escapeHtml(s) {
  return String(s ?? '')
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;');
}

function emptyStateHtml(message, style = 'padding:8px 0;') {
  return `<div class="rc-desc" style="${style}">${escapeHtml(message)}</div>`;
}

async function copyText(text) {
  const value = String(text ?? '');
  try {
    if (navigator.clipboard?.writeText) {
      await navigator.clipboard.writeText(value);
      return true;
    }
  } catch {}
  const previousFocus = document.activeElement;
  const textarea = document.createElement('textarea');
  textarea.value = value;
  textarea.readOnly = true;
  textarea.style.cssText = 'position:fixed;top:0;left:0;opacity:0;font-size:16px';
  textarea.setAttribute('aria-hidden', 'true');
  document.body.appendChild(textarea);
  let copied = false;
  try {
    textarea.focus({ preventScroll: true });
    textarea.select();
    copied = typeof document.execCommand === 'function' && document.execCommand('copy');
  } catch {} finally {
    textarea.remove();
    if (previousFocus?.isConnected) previousFocus.focus({ preventScroll: true });
  }
  if (!copied) showToast('复制失败，请检查浏览器剪贴板权限后重试', 'error');
  return copied;
}

function basename(path) {
  if (!path) return '未设置目录';
  const parts = String(path).replace(/[\\/]+$/, '').split(/[\\/]/);
  return parts[parts.length - 1] || path;
}



const INLINE_PATH_EXTS_BARE = new Set([
  'html', 'htm', 'js', 'mjs', 'cjs', 'jsx', 'ts', 'tsx', 'css', 'scss', 'less', 'sass',
  'json', 'jsonc', 'cs', 'csproj', 'sln', 'slnx', 'xaml', 'xml', 'py', 'go', 'rs',
  'java', 'kt', 'kts', 'c', 'cpp', 'cc', 'h', 'hpp', 'sh', 'bash', 'zsh', 'ps1', 'psm1',
  'yaml', 'yml', 'toml', 'ini', 'sql', 'md', 'markdown', 'mdx', 'txt', 'csv', 'tsv',
  'svg', 'png', 'jpg', 'jpeg', 'gif', 'webp', 'bmp', 'ico', 'avif', 'pdf', 'mp4', 'webm',
  'mov', 'm4v', 'mp3', 'wav', 'ogg', 'm4a', 'flac', 'vue', 'svelte', 'astro', 'php',
  'rb', 'swift', 'dart', 'lua', 'proto', 'graphql', 'gql'
]);

// A directory component distinguishes paths from expressions such as console.log or process.env.
const INLINE_PATH_EXTS_WITH_SLASH = new Set([
  ...INLINE_PATH_EXTS_BARE, 'config', 'env', 'log', 'bat', 'cmd', 'r', 'http', 'rest',
  'gitignore', 'gitattributes', 'editorconfig', 'dockerfile'
]);

function extractRefLineRange(rawTarget) {
  let clean = String(rawTarget || '').trim();
  let startLine = null;
  let endLine = null;
  const hashMatch = clean.match(/#L(\d+)(?:-L?(\d+))?$/i);
  if (hashMatch) {
    startLine = Number(hashMatch[1]);
    endLine = hashMatch[2] ? Number(hashMatch[2]) : startLine;
    clean = clean.slice(0, hashMatch.index);
  } else {
    const colonMatch = clean.match(/:(\d+)(?:-(\d+))?$/);
    if (colonMatch && colonMatch.index > 2 && !/^https?:\/\//i.test(clean)) {
      startLine = Number(colonMatch[1]);
      endLine = colonMatch[2] ? Number(colonMatch[2]) : startLine;
      clean = clean.slice(0, colonMatch.index);
    }
  }
  const lineLabel = startLine ? (endLine && endLine !== startLine ? `#L${startLine}-${endLine}` : `#L${startLine}`) : '';
  return { cleanTarget: clean, startLine, endLine, lineLabel };
}

// Match the preview service for Markdown /C:/ links and previously resolved D:\C:\ paths.
const EXTRA_DRIVE_PREFIX = /^(?:[A-Za-z]:)?[\\/](?=[A-Za-z]:[\\/])/;

function decodeDisplayPath(raw) {
  let s = String(raw || '').trim();
  const isFileUri = /^file:\/\//i.test(s);
  if (isFileUri) {
    s = s.replace(/^file:\/\/localhost\//i, '').replace(/^file:\/\/\//i, '');
    if (/^file:\/\//i.test(s)) s = s.replace(/^file:\/\//i, '');
  }
  if (isFileUri || (s.startsWith('/') && EXTRA_DRIVE_PREFIX.test(s))) {
    try { s = decodeURIComponent(s); } catch {}
  }
  s = s.replace(EXTRA_DRIVE_PREFIX, '');
  return /^[A-Za-z]:[\\/]/.test(s) ? s.replaceAll('/', '\\') : s;
}

function getRefVisualMeta(pathOrUrl, isUrl, isDirHint) {
  if (isUrl) return { badgeText: '🔗', badgeClass: 'b-url', kind: 'url' };
  const clean = String(pathOrUrl || '').trim();
  if (isDirHint || /[\\/]$/.test(clean)) return { badgeText: '📁', badgeClass: 'b-dir', kind: 'dir' };
  const name = basename(clean);
  const dotIdx = name.lastIndexOf('.');
  const ext = dotIdx > 0 ? name.slice(dotIdx + 1).toLowerCase() : '';
  if (!ext) {
    if (clean.includes('/') || clean.includes('\\')) return { badgeText: '📁', badgeClass: 'b-dir', kind: 'dir' };
    return { badgeText: '📄', badgeClass: 'b-file', kind: 'file' };
  }
  if (ext === 'html' || ext === 'htm') return { badgeText: '</>', badgeClass: 'b-html', kind: 'file' };
  if (ext === 'js' || ext === 'mjs' || ext === 'cjs' || ext === 'jsx') return { badgeText: 'JS', badgeClass: 'b-js', kind: 'file' };
  if (ext === 'ts' || ext === 'tsx') return { badgeText: 'TS', badgeClass: 'b-ts', kind: 'file' };
  if (ext === 'css' || ext === 'scss' || ext === 'less' || ext === 'sass') return { badgeText: '{}', badgeClass: 'b-css', kind: 'file' };
  if (ext === 'json' || ext === 'jsonc') return { badgeText: '{}', badgeClass: 'b-json', kind: 'file' };
  if (ext === 'cs' || ext === 'csproj' || ext === 'sln' || ext === 'slnx' || ext === 'xaml') return { badgeText: 'C#', badgeClass: 'b-cs', kind: 'file' };
  if (ext === 'py') return { badgeText: 'PY', badgeClass: 'b-py', kind: 'file' };
  if (ext === 'md' || ext === 'markdown' || ext === 'mdx') return { badgeText: 'MD', badgeClass: 'b-md', kind: 'file' };
  if (ext === 'svg') return { badgeText: 'SVG', badgeClass: 'b-svg', kind: 'file' };
  if (['png', 'jpg', 'jpeg', 'gif', 'webp', 'bmp', 'ico', 'avif'].includes(ext)) return { badgeText: 'IMG', badgeClass: 'b-img', kind: 'file' };
  if (['ps1', 'psm1', 'sh', 'bash', 'bat', 'cmd'].includes(ext)) return { badgeText: '⚡', badgeClass: 'b-ps1', kind: 'file' };
  if (ext === 'pdf') return { badgeText: 'PDF', badgeClass: 'b-html', kind: 'file' };
  return { badgeText: ext.slice(0, 3).toUpperCase(), badgeClass: 'b-file', kind: 'file' };
}

function looksLikeInlinePath(code) {
  const s = String(code || '').trim();
  if (!s || s.length > 260) return false;
  if (/[\r\n<>"'`()=;*?]/.test(s)) return false;
  if (/^https?:\/\//i.test(s)) return false;
  if (/^file:\/\//i.test(s)) return true;

  const { cleanTarget } = extractRefLineRange(s);
  if (!cleanTarget) return false;

  if (/^[A-Za-z]:[\\/]/.test(decodeDisplayPath(cleanTarget))) return true;
  if (/\s/.test(cleanTarget)) return false;
  if (cleanTarget.startsWith('/api/')) return false;

  const hasSlash = cleanTarget.includes('/') || cleanTarget.includes('\\');
  const dotIdx = cleanTarget.lastIndexOf('.');
  const slashIdx = Math.max(cleanTarget.lastIndexOf('/'), cleanTarget.lastIndexOf('\\'));
  const ext = dotIdx > slashIdx && dotIdx > 0 ? cleanTarget.slice(dotIdx + 1).toLowerCase() : '';

  if (hasSlash) {
    if (/[\\/]$/.test(cleanTarget) && !cleanTarget.startsWith('/')) return true;
    return !!ext && INLINE_PATH_EXTS_WITH_SLASH.has(ext);
  }

  return /^[A-Za-z0-9_\-\u4e00-\u9fa5]/.test(cleanTarget) && !!ext && INLINE_PATH_EXTS_BARE.has(ext);
}

function buildRefPillHtml({ label, rawTarget, isDirHint = false, compact = false }) {
  const raw = String(rawTarget || '').trim();
  const isUrl = /^https?:\/\//i.test(raw);
  const { cleanTarget, startLine, endLine, lineLabel } = extractRefLineRange(raw);
  const displayTarget = isUrl ? raw : decodeDisplayPath(cleanTarget);
  const meta = getRefVisualMeta(displayTarget, isUrl, isDirHint);

  let displayLabel = label ? String(label).trim() : '';
  if (!displayLabel) {
    if (isUrl) {
      try {
        const u = new URL(raw);
        displayLabel = u.host + (u.pathname && u.pathname !== '/' ? u.pathname : '');
      } catch {
        displayLabel = raw;
      }
    } else {
      displayLabel = basename(displayTarget) || displayTarget;
    }
  } else if (!isUrl && lineLabel && displayLabel.endsWith(lineLabel)) {
    displayLabel = displayLabel.slice(0, -lineLabel.length);
  }

  const tip = isUrl
    ? `左键/Ctrl+单击在浏览器打开 · 右键更多操作\n${raw}`
    : `左键右侧预览 · Ctrl+单击默认应用/浏览器打开 · 右键更多操作\n${displayTarget}${lineLabel}`;

  return `<button type="button" class="ref-pill${compact ? ' is-compact' : ''}" ` +
    `data-ref-target="${escapeHtml(raw)}" ` +
    `data-ref-kind="${escapeHtml(meta.kind)}" ` +
    (startLine ? `data-ref-start="${startLine}" ` : '') +
    (endLine ? `data-ref-end="${endLine}" ` : '') +
    `data-ref-label="${escapeHtml(displayLabel)}" ` +
    `title="${escapeHtml(tip)}">` +
    `<span class="ref-badge ${meta.badgeClass}">${escapeHtml(meta.badgeText)}</span>` +
    `<span class="ref-name">${escapeHtml(displayLabel)}</span>` +
    (lineLabel ? `<span class="ref-line">${escapeHtml(lineLabel)}</span>` : '') +
    (isUrl ? `<span class="ref-ext-arrow">↗</span>` : '') +
    `</button>`;
}

function buildCodeBlockHtml(blk) {
  const codeText = String(blk.code || '');
  const lineCount = codeText.replace(/\r\n/g, '\n').split('\n').length;
  const isLong = lineCount > 24;
  const langLower = String(blk.lang || 'text').trim().toLowerCase();
  const isSvg = langLower === 'svg' || (langLower === 'xml' && /<svg[\s>]/i.test(codeText));
  const isHtml = langLower === 'html' || langLower === 'htm';
  const previewBtn = (isSvg || isHtml)
    ? `<button class="btn-link btn-preview-code" data-preview-lang="${isSvg ? 'svg' : 'html'}" type="button">👁️ 右侧预览</button>`
    : '';
  return `<div class="code-block-wrap${isLong ? ' is-clamped' : ''}">` +
    `<div class="code-block-head">` +
      `<button class="code-block-toggle-title" data-code-toggle="collapse" title="点击收起或展开代码块" type="button">` +
        `<span class="code-chevron">▾</span>` +
        `<span>${escapeHtml(blk.lang || 'text')}</span>` +
        `<span class="code-line-count">${lineCount} 行</span>` +
      `</button>` +
      `<div class="code-block-head-actions">${previewBtn}<button class="btn-link btn-copy-code" type="button">复制</button><button class="btn-link btn-collapse-code" data-code-toggle="collapse" type="button">收起</button></div>` +
    `</div>` +
    `<pre><code>${escapeHtml(codeText)}</code></pre>` +
    (isLong ? `<div class="code-clamp-footer"><button class="code-clamp-btn" data-code-toggle="expand" type="button">▾ 展开全部 (${lineCount} 行)</button></div>` : '') +
    `</div>`;
}

function handleCodeBlockToggle(toggleBtn) {
  const wrap = toggleBtn?.closest('.code-block-wrap');
  if (!wrap) return false;
  const mode = toggleBtn.dataset.codeToggle;
  if (mode === 'expand') {
    wrap.classList.remove('is-clamped', 'is-collapsed');
  } else if (wrap.classList.contains('is-collapsed')) {
    wrap.classList.remove('is-collapsed', 'is-clamped');
  } else {
    wrap.classList.add('is-collapsed');
    wrap.classList.remove('is-clamped');
  }
  const collapsed = wrap.classList.contains('is-collapsed');
  const chev = wrap.querySelector('.code-chevron');
  const collapseBtn = wrap.querySelector('.btn-collapse-code');
  if (chev) chev.textContent = collapsed ? '▸' : '▾';
  if (collapseBtn) collapseBtn.textContent = collapsed ? '展开' : '收起';
  return true;
}

function renderMarkdown(text) {
  if (!text) return '';
  const codeBlocks = [];
  const inlineTokens = [];
  const stashToken = (htmlStr) => {
    inlineTokens.push(htmlStr);
    return `\u0000TOK${inlineTokens.length - 1}\u0000`;
  };
  const stashCodeBlock = (lang, code) => {
    codeBlocks.push({ lang: lang || 'text', code });
    return `\u0000CODE${codeBlocks.length - 1}\u0000`;
  };

  // A file excerpt can contain NUL. Keep it distinct from the internal placeholder delimiters.
  let src = String(text).replaceAll('\0', '\uFFFD').replace(/```([a-zA-Z0-9_-]*)\r?\n([\s\S]*?)```/g, (_, lang, code) => stashCodeBlock(lang, code));

  // Streaming unclosed fenced block
  src = src.replace(/(^|\r?\n)```([a-zA-Z0-9_-]*)\r?\n([\s\S]+)$/, (_, lead, lang, code) => `${lead}${stashCodeBlock(lang, code)}`);

  // Raw un-fenced <svg>...</svg> (complete & streaming) at line start
  src = src.replace(/(^|\r?\n)([ \t]*<svg\b[^>]*>[\s\S]*?<\/svg>[ \t]*)(?=\r?\n|$)/gi, (_, lead, svgCode) => `${lead}${stashCodeBlock('svg', svgCode.trim())}`);
  src = src.replace(/(^|\r?\n)([ \t]*<svg\b[^>]*>[\s\S]+)$/i, (_, lead, svgCode) => `${lead}${stashCodeBlock('svg', svgCode.trimStart())}`);

  // Raw un-fenced HTML document (complete & streaming <!doctype html>) at line start
  src = src.replace(/(^|\r?\n)([ \t]*(?:<!doctype\s+html[^>]*>\s*)?<html\b[^>]*>[\s\S]*?<\/html>[ \t]*)(?=\r?\n|$)/gi, (_, lead, htmlCode) => `${lead}${stashCodeBlock('html', htmlCode.trim())}`);
  src = src.replace(/(^|\r?\n)([ \t]*<!doctype\s+html\b[\s\S]+)$/i, (_, lead, htmlCode) => `${lead}${stashCodeBlock('html', htmlCode.trimStart())}`);

  // Dispatch tags <<<NEXT:...>>> / <<<PARALLEL:...>>> / <<<PIPELINE:...>>> / <<<DONE>>> -> clean orchestration pill
  src = src.replace(/(^|\r?\n)[ \t]*<<<\s*(NEXT|PARALLEL|PIPELINE)\s*:\s*((?:(?!>>>)[^\r\n])+?)\s*>>>[ \t]*(?=\r?\n|$)/gi, (_, lead, kind, body) => {
    const labelMap = { NEXT: '↪ 调度下一棒', PARALLEL: '⚡ 并行调度', PIPELINE: '⛓️ 顺序接力' };
    const cleanBody = body.trim();
    return `${lead}${stashToken(`<span class="dispatch-tag-pill">${escapeHtml(labelMap[kind.toUpperCase()] || '↪ 调度')}：${escapeHtml(cleanBody)}</span>`)}`;
  });
  src = src.replace(/(^|\r?\n)[ \t]*<<<\s*DONE\s*>>>[ \t]*(?=\r?\n|$)/gi, (_, lead) =>
    `${lead}${stashToken(`<span class="dispatch-tag-pill done">✓ 本轮协作完成</span>`)}`
  );

  // Markdown links [label](target) -> file/folder/url interactive pill
  src = src.replace(/(^|[^!])\[([^\]\n]+)\]\(([^)\n]+)\)/g, (full, prefix, label, rawTarget) => {
    const target = rawTarget.trim();
    const looksValid = /^(https?:\/\/|file:\/\/\/?|[A-Za-z]:[\\/]|\.{0,2}[\\/])/i.test(target)
      || /[\\/]/.test(target)
      || looksLikeInlinePath(target);
    if (!looksValid) return full;
    return prefix + stashToken(buildRefPillHtml({ label, rawTarget: target }));
  });

  // Inline backticks -> interactive file pill if path-like, otherwise plain <code>
  src = src.replace(/`([^`\n]+)`/g, (_, code) => {
    if (looksLikeInlinePath(code)) {
      return stashToken(buildRefPillHtml({ label: '', rawTarget: code.trim() }));
    }
    return stashToken(`<code>${escapeHtml(code)}</code>`);
  });

  // Bare http/https URLs outside backticks/links (do NOT trigger on quoted XML/HTML attributes like xmlns="http://...")
  src = src.replace(/(^|[\s(（\[【：:])(https?:\/\/[^\s<>"'`\u0000\]）】)]+)/g, (_, prefix, rawUrl) => {
    let url = rawUrl;
    let suffix = '';
    while (/[.,;:!?。，；：！？]$/.test(url)) {
      suffix = url.slice(-1) + suffix;
      url = url.slice(0, -1);
    }
    if (!url) return prefix + rawUrl;
    return prefix + stashToken(buildRefPillHtml({ label: '', rawTarget: url })) + suffix;
  });

  src = escapeHtml(src);
  src = src.replace(/\*\*([^*]+)\*\*/g, '<strong>$1</strong>');
  src = src.replace(/(^|[\s(（])(@[a-zA-Z0-9_\-\u4e00-\u9fa5:/\\.]+)/g, '$1<span class="mention-tag">$2</span>');

  const lines = src.split(/\r?\n/);
  const html = [];
  let inList = false;

  for (const line of lines) {
    const bullet = /^[-*]\s+/.exec(line);
    if (bullet) {
      if (!inList) html.push('<ul>');
      inList = true;
      html.push(`<li>${line.slice(bullet[0].length)}</li>`);
      continue;
    }
    if (inList) html.push('</ul>');
    inList = false;
    if (!line.trim()) continue;
    const code = /^\u0000CODE(\d+)\u0000$/.exec(line);
    if (code) {
      html.push(buildCodeBlockHtml(codeBlocks[Number(code[1])]));
      continue;
    }
    const prefix = /^(###?\s+|&gt;\s?)/.exec(line)?.[0] || '';
    const tag = !prefix ? 'p' : prefix.startsWith('&gt;') ? 'blockquote' : prefix.startsWith('###') ? 'h4' : 'h3';
    html.push(`<${tag}>${line.slice(prefix.length)}</${tag}>`);
  }
  if (inList) html.push('</ul>');
  return html.join('')
    .replace(/\u0000TOK(\d+)\u0000/g, (_, idx) => inlineTokens[Number(idx)] ?? '')
    .replace(/\u0000CODE(\d+)\u0000/g, (_, idx) => buildCodeBlockHtml(codeBlocks[Number(idx)]));
}

const paintedMarkdown = new WeakMap();

// Only commit complete blocks. Keep a trailing list, open fence or multiline markup in the editable tail.
function stableMarkdownLength(text) {
  let through = 0;
  let start = 0;
  while (start < text.length) {
    const end = text.indexOf('\n', start);
    if (end < 0) break;
    const line = text.slice(start, end).replace(/\r$/, '');
    start = end + 1;
    if (/^```[\w-]*$/.test(line)) {
      const close = text.indexOf('```', start);
      if (close < 0) break;
      start = text.indexOf('\n', close) + 1;
      if (!start || text.slice(close + 3, start - 1).trim()) break;
    } else if (/```|<<<|^\s*<(?:svg|html|!doctype)\b/i.test(line) ||
               line.replace(/\*\*[^*]+\*\*/g, '').includes('**')) {
      break;
    }
    if (!/^[-*]\s+/.test(line)) through = start;
  }
  return through;
}

function paintMarkdown(body, text) {
  const prior = paintedMarkdown.get(body);
  const append = prior && (!prior.anchor || prior.anchor.parentNode === body) && text.startsWith(prior.text);
  const offset = append ? prior.offset : 0;
  const anchor = append ? prior.anchor : null;
  if (anchor) {
    while (body.lastChild !== anchor) body.lastChild.remove();
  } else body.replaceChildren();
  const tail = text.slice(offset);
  const length = stableMarkdownLength(tail);
  if (length) body.insertAdjacentHTML('beforeend', renderMarkdown(tail.slice(0, length)));
  paintedMarkdown.set(body, { text, offset: offset + length, anchor: body.lastChild });
  if (length < tail.length) body.insertAdjacentHTML('beforeend', renderMarkdown(tail.slice(length)));
}

// ---- Universal Custom Obsidian Select (cselect) ----

const customSelectRegistry = new WeakMap();
let activeCselectPortal = null;
let modalLayerManager = null;
let modalFocusBound = false;
const isImeKey = (event) => event.isComposing || event.keyCode === 229;

function closeActiveCselect() {
  if (!activeCselectPortal) return;
  activeCselectPortal.menu.remove();
  activeCselectPortal.trigger.setAttribute('aria-expanded', 'false');
  activeCselectPortal.trigger.removeAttribute('aria-controls');
  activeCselectPortal = null;
  modalLayerManager?.sync();
}

function syncCustomSelect(selectEl) {
  const rec = customSelectRegistry.get(selectEl);
  if (!rec) return;
  rec.wrap.hidden = selectEl.hidden;
  rec.trigger.disabled = selectEl.disabled;
  const opt = selectEl.options[selectEl.selectedIndex];
  let displayLabel = opt ? opt.textContent : '请选择';
  if (selectEl.id === 'heroDirectModel' || selectEl.id === 'directChatModelSelect') {
    const isHero = selectEl.id === 'heroDirectModel';
    const m = isHero ? null : (state.draftRoom?.members?.[0] || state.detail?.members?.[0]);
    const agentId = isHero ? $('heroDirectAgent')?.value : (m?.agentId || $('directChatAgentSelect')?.value);
    const agent = state.agents.find((a) => a.id === agentId);
    const effort = isHero ? state.heroDirectEffort : m?.reasoningEffortOverride;
    const model = (!isHero && m?.modelOverride) || selectEl.value || agent?.defaultModel || agent?.cliDefaultModel || '';
    const eff = effort || getRememberedModelEffort(agent, model);
    if (eff) displayLabel += ` · ${shortEffortLabel(eff)}`;
  }
  rec.label.textContent = displayLabel;
  const name = selectEl.getAttribute('aria-label');
  if (name) rec.trigger.setAttribute('aria-label', name + '，' + rec.label.textContent);
  const tip = opt ? opt.textContent : (selectEl.title || '');
  rec.trigger.removeAttribute('title');
  if (tip) rec.trigger.setAttribute('data-tip', tip);
  else rec.trigger.removeAttribute('data-tip');
}

function openCselectMenu(selectEl, rec) {
  const alreadyOpen = activeCselectPortal?.select === selectEl;
  closeActiveCselect();
  if (alreadyOpen || selectEl.disabled) return;

  const menu = document.createElement('div');
  menu.className = 'cselect-menu';
  const opts = [...selectEl.options].filter((opt) => !opt.hidden);
  const optBtns = [];
  const groupHeaders = [];
  const list = document.createElement('div');
  list.id = 'activeSelectOptions';
  list.setAttribute('role', 'listbox');
  list.setAttribute('aria-label', selectEl.getAttribute('aria-label') || selectEl.title || rec.label.textContent);
  let searchInp = null;

  if (opts.length > 10) {
    searchInp = document.createElement('input');
    searchInp.type = 'text';
    searchInp.className = 'cselect-search';
    searchInp.placeholder = '搜索过滤选项…';
    searchInp.addEventListener('click', (e) => e.stopPropagation());
    searchInp.addEventListener('mousedown', (e) => e.stopPropagation());
    searchInp.addEventListener('input', () => {
      const q = searchInp.value.trim().toLowerCase();
      for (const item of optBtns) {
        const hide = q !== '' && !item.searchText.includes(q);
        if (item.btn.hidden !== hide) item.btn.hidden = hide;
      }
      for (const { el, btns } of groupHeaders) {
        const hide = !btns.some((b) => !b.hidden);
        if (el.hidden !== hide) el.hidden = hide;
      }
    });
    searchInp.setAttribute('aria-label', '筛选选项');
    menu.appendChild(searchInp);
  }

  let lastGroup = null;
  let currentGroupEntry = null;
  opts.forEach((opt, index) => {
    const isSelected = opt.selected;
    const parentGroup = opt.parentElement?.tagName === 'OPTGROUP' ? opt.parentElement : null;
    if (parentGroup !== lastGroup) {
      lastGroup = parentGroup;
      if (parentGroup) {
        const hdr = document.createElement('div');
        hdr.className = 'cselect-group-label';
        hdr.textContent = parentGroup.label || '';
        list.appendChild(hdr);
        currentGroupEntry = { el: hdr, btns: [] };
        groupHeaders.push(currentGroupEntry);
      } else {
        currentGroupEntry = null;
      }
    }
    const btn = document.createElement('button');
    btn.type = 'button';
    btn.className = 'cselect-option' + (isSelected ? ' selected' : '');
    btn.disabled = opt.disabled || !!opt.closest('optgroup:disabled');
    btn.dataset.cselectIndex = String(index);
    btn.setAttribute('role', 'option');
    btn.setAttribute('aria-selected', String(isSelected));
    btn.innerHTML = `<span>${escapeHtml(opt.textContent)}</span>` +
      (isSelected ? `<span class="cselect-check">✓</span>` : '');
    list.appendChild(btn);
    if (currentGroupEntry) currentGroupEntry.btns.push(btn);
    optBtns.push({ btn, searchText: `${opt.textContent || ''} ${opt.value || ''} ${parentGroup?.label || ''}`.toLowerCase() });
  });

  list.addEventListener('click', (e) => {
    const btn = e.target.closest('[data-cselect-index]');
    if (!btn || !list.contains(btn) || btn.disabled) return;
    const opt = opts[Number(btn.dataset.cselectIndex)];
    if (!opt) return;
    e.stopPropagation();
    closeActiveCselect();
    rec.trigger.focus();
    if (selectEl.hasAttribute('data-hop-limit') && opt.value === CUSTOM_HOPS_VALUE) {
      openHopLimitCustom(selectEl);
      return;
    }
    selectEl.value = opt.value;
    selectEl.dispatchEvent(new Event('change', { bubbles: true }));
    syncCustomSelect(selectEl);
  });
  menu.appendChild(list);
  menu.addEventListener('keydown', e => {
    if (isImeKey(e)) return;
    if (e.key === 'Escape' || e.key === 'Tab') {
      closeActiveCselect();
      rec.trigger.focus();
      if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); }
      return;
    }
    const searchEnter = e.key === 'Enter' && e.target === searchInp;
    const navKey = e.key === 'ArrowDown' || e.key === 'ArrowUp' || e.key === 'Home' || e.key === 'End';
    if (!searchEnter && !navKey) return;
    if (e.target === searchInp && (e.key === 'Home' || e.key === 'End')) return;
    const choices = [];
    for (const { btn } of optBtns) if (!btn.hidden && !btn.disabled) choices.push(btn);
    if (!choices.length) return;
    if (searchEnter) {
      e.preventDefault();
      choices[0].click();
      return;
    }
    const index = choices.indexOf(document.activeElement);
    let next;
    if (e.key === 'ArrowDown') next = (index + 1) % choices.length;
    else if (e.key === 'ArrowUp') next = index <= 0 ? choices.length - 1 : index - 1;
    else if (e.key === 'Home') next = 0;
    else next = choices.length - 1;
    e.preventDefault();
    choices[next].focus();
  });
  (rec.trigger.closest('.modal-backdrop') || document.body).appendChild(menu);
  const rect = rec.trigger.getBoundingClientRect();
  const menuW = Math.min(380, Math.max(rect.width, menu.offsetWidth || 200));
  const menuH = Math.min(320, menu.scrollHeight || 160);
  const spaceBelow = window.innerHeight - rect.bottom - 10;
  const top = spaceBelow >= menuH || spaceBelow >= rect.top
    ? Math.min(window.innerHeight - menuH - 8, rect.bottom + 5)
    : Math.max(8, rect.top - menuH - 5);
  const left = Math.min(window.innerWidth - menuW - 8, Math.max(8, rect.left));

  menu.style.top = `${top}px`;
  menu.style.left = `${left}px`;
  menu.style.width = `${menuW}px`;

  rec.trigger.setAttribute('aria-expanded', 'true');
  rec.trigger.setAttribute('aria-controls', list.id);
  activeCselectPortal = { select: selectEl, trigger: rec.trigger, menu };
  modalLayerManager?.sync();
  const initial = searchInp || list.querySelector('[aria-selected="true"]:enabled') || list.querySelector(':enabled');
  initial?.focus();
}

let customSelectGlobalBound = false;

function initCustomSelects() {
  document.querySelectorAll('select').forEach((selectEl) => {
    if (customSelectRegistry.has(selectEl) || selectEl.closest('#modalAgentSwitch, #agentFailoverSettings, .thinking-box, #settingTranslationModel')) return;
    if (selectEl.hasAttribute('data-hop-limit')) populateHopLimitOptions(selectEl);
    const isPill = selectEl.classList.contains('select-pill');
    const isAgentPill = selectEl.classList.contains('agent-pill');
    const wrap = document.createElement('div');
    wrap.className = `cselect-wrap ${isPill ? 'pill' : 'full'}${isAgentPill ? ' agent-pill' : ''}`;
    wrap.hidden = selectEl.hidden;

    const trigger = document.createElement('button');
    trigger.type = 'button';
    trigger.className = 'cselect-trigger';
    trigger.setAttribute('aria-expanded', 'false');
    trigger.setAttribute('aria-haspopup', 'listbox');

    const label = document.createElement('span');
    label.className = 'cselect-label';
    const caret = document.createElement('span');
    caret.className = 'cselect-caret';
    caret.innerHTML = `<svg width="11" height="11" viewBox="0 0 12 12" fill="none" stroke="currentColor" stroke-width="1.5"><path d="M3 4.5l3 3 3-3"/></svg>`;

    trigger.append(label, caret);
    selectEl.parentNode.insertBefore(wrap, selectEl);
    wrap.append(selectEl, trigger);
    selectEl.classList.add('cselect-native-hidden');

    const rec = { wrap, trigger, label };
    customSelectRegistry.set(selectEl, rec);
    syncCustomSelect(selectEl);

    function openDirectSwitch() {
      if (selectEl.id !== 'directChatAgentSelect' || state.draftRoom || !state.detail?.members?.[0]) return false;
      agentSwitch.open(state.detail.members[0].id);
      return true;
    }
    trigger.onclick = (e) => {
      e.stopPropagation();
      if (openDirectSwitch()) return;
      if (selectEl.id === 'heroDirectModel' || selectEl.id === 'directChatModelSelect') {
        openSelectCascadingModelPicker(selectEl, rec.trigger);
        return;
      }
      openCselectMenu(selectEl, rec);
    };
    trigger.addEventListener('keydown', e => {
      if (!isImeKey(e) && (e.key === 'ArrowDown' || e.key === 'ArrowUp')) {
        e.preventDefault();
        if (!openDirectSwitch()) openCselectMenu(selectEl, rec);
      }
    });
    selectEl.addEventListener('change', () => syncCustomSelect(selectEl));

    const obs = new MutationObserver(() => syncCustomSelect(selectEl));
    obs.observe(selectEl, { childList: true, subtree: true, attributes: true, attributeFilter: ['hidden', 'disabled'] });
  });

  if (!customSelectGlobalBound) {
    customSelectGlobalBound = true;
    document.addEventListener('click', (e) => {
      if (activeCselectPortal && !activeCselectPortal.menu.contains(e.target) && !activeCselectPortal.trigger.contains(e.target)) {
        closeActiveCselect();
      }
    });
    window.addEventListener('resize', closeActiveCselect);
  }
}

// ---- Desktop Host Bridge Callbacks ----

function postDesktopMessage(payload) {
  try { window.chrome?.webview?.postMessage(payload); } catch {}
}

window.__chorusWindowState = (isMaximized) => {
  const icon = $('winMaxIcon');
  if (!icon) return;
  icon.innerHTML = isMaximized
    ? '<path d="M3.5 3.5V2h6.5v6.5H8.5" stroke="currentColor" stroke-width="1.1"/><rect x="2" y="3.5" width="6.5" height="6.5" rx="0.8" stroke="currentColor" stroke-width="1.1"/>'
    : '<rect x="2" y="2" width="8" height="8" rx="1" stroke="currentColor" stroke-width="1.2"/>';
};

window.__chorusOpenSettings = () => openSettingsModal('general');
window.__chorusJumpConversation = (id) => { if (id) selectConversation(id); };
window.__chorusRequestClosePrompt = () => {
  $('closeRememberCheckbox').checked = false;
  $('modalClosePrompt').hidden = false;
};

// ---- Init & Settings ----

async function init() {
  initAmbientVisuals();
  dispatchHub = createDispatchHubController({ onJumpToMessage: jumpToTimelineMessage });
  initPaneResizers();
  bindEvents();
  bindHopLimitCustomControls();
  bindModalFocus();
  $('btnRetryStartup').onclick = () => loadStartup(false);
  await loadStartup(true);
  inbox.start();
  scheduleAutoUpdateCheck({ immediateInitial: true });
}

async function loadStartup(firstVisit) {
  const results = await Promise.allSettled([loadSystemInfo(), loadSettings(), loadAgents(), loadTeamRoleCatalog(), loadPresets(), loadConversations(), workspace.load()]);
  $('startupFailure').hidden = results.every(r => r.status === 'fulfilled');
  if (!state.settings.defaultWorkspace) {
    state.settings.defaultWorkspace =
      state.settings.recentWorkspaces?.[0] ||
      state.systemInfo?.userProfileDir ||
      '';
  }
  state.heroWorkspace = state.settings.defaultWorkspace || '';
  state.heroUseWorktree = !!state.settings.defaultUseWorktree;
  applyAppearanceSettings();
  renderConversationLists();
  watchDiscovery();
  if (!firstVisit || state.activeId || state.draftRoom || loadingConversation) return;
  if (restoredComposerKey) {
    const key = restoredComposerKey;
    restoredComposerKey = null;
    if (key === 'home' || key.startsWith('home:')) { renderHeroState(); return; }
    if (state.conversations.some(c => c.conversation.id === key)) {
      await selectConversation(key, false);
      return;
    }
  }
  if (state.settings.startupView === 'last' && state.conversations.length > 0) {
    const saved = state.conversations.find(c => c.conversation.id === state.systemInfo.lastViewed);
    await selectConversation((saved || state.conversations[0]).conversation.id, false);
  } else {
    renderHeroState();
  }
}

let discoveryTimer, discoveryVersion = 0;
async function watchDiscovery(refreshed = false) {
  const version = ++discoveryVersion;
  clearTimeout(discoveryTimer);
  try {
    const status = await api('/api/agents/discovery-status');
    if (version !== discoveryVersion) return;
    const wasPending = !!state.discoveryPending?.length;
    state.discoveryPending = status.pending || [];
    const label = status.error ? '有智能体探测失败，可在设置中重试。' :
      state.discoveryPending.length ? '正在探测 ' + state.discoveryPending.join('、') : '';
    if (state.discoveryPending.length) discoveryTimer = setTimeout(watchDiscovery, 900);
    else if (refreshed || wasPending || state.systemInfo.isDesktop && !state.initialDiscoveryRead) {
      state.initialDiscoveryRead = true;
      if (!refreshed) await loadAgents();
      if (!$('modalSettings').hidden && !state.dirtyAgentIds.size) renderAgentManagerList();
    }
    $('probeStatus').textContent = label;
    if (label) $('heroReadyStatus').textContent = label;
    if (refreshed) showToast(label || `已探测 ${getExecutableAgents().length} 个可用智能体`);
  } catch { $('probeStatus').textContent = '探测状态暂不可用，可重新探测。'; }
}

async function loadSystemInfo() {
  state.systemInfo = await api('/api/system/info');
  $('windowControls').hidden = !state.systemInfo.isDesktop;
  $('aboutVersion').textContent = `v${state.systemInfo.version} · 多智能体协同与群聊桌面工作台`;
  $('aboutDataDir').textContent = state.systemInfo.dataDir || '-';
  $('aboutDbPath').textContent = state.systemInfo.dbPath || '-';
  if ($('cornerVersionTag')) $('cornerVersionTag').textContent = `v${state.systemInfo.version}`;
}

function formatUpdateBytes(bytes) {
  const n = Number(bytes || 0);
  if (n < 1024) return `${n} B`;
  if (n < 1024 * 1024) return `${(n / 1024).toFixed(1)} KB`;
  return `${(n / (1024 * 1024)).toFixed(1)} MB`;
}

let updatePollTimer = null;
let updateStartupPromptPending = true;
const UPDATE_SKIPPED_VERSION_KEY = 'ac_update_skipped_version';
const UPDATE_HIGHLIGHT_SECTIONS = [
  ['features', '新增功能'],
  ['fixes', '问题修复'],
  ['improvements', '体验优化']
];

function normalizeUpdateVersion(version) {
  return String(version || '').trim().replace(/^v/i, '');
}

function hasNewUpdate(snap) {
  return !!snap &&
    ['available', 'downloading', 'ready', 'applying'].includes(String(snap.status || '')) &&
    !!snap.latestVersion;
}

function getSkippedUpdateVersion() {
  try { return normalizeUpdateVersion(localStorage.getItem(UPDATE_SKIPPED_VERSION_KEY)); }
  catch { return ''; }
}

function skipUpdateVersion(version) {
  const normalized = normalizeUpdateVersion(version);
  if (!normalized) return;
  try { localStorage.setItem(UPDATE_SKIPPED_VERSION_KEY, normalized); } catch { /* storage can be unavailable */ }
}

function isUpdateVersionSkipped(version) {
  const normalized = normalizeUpdateVersion(version);
  return !!normalized && normalized === getSkippedUpdateVersion();
}

function syncUpdateAttentionDots() {
  const snap = state.updateState;
  const showEntry = hasNewUpdate(snap) && !isUpdateVersionSkipped(snap.latestVersion);

  const pill = $('btnUpdatePill');
  if (pill) pill.hidden = !showEntry;
  const aboutDot = $('settingsAboutDot');
  if (aboutDot) aboutDot.hidden = !showEntry;
  const entryDot = $('settingsEntryUpdateDot');
  if (entryDot) entryDot.hidden = !showEntry;
  const cornerTag = $('cornerVersionTag');
  if (cornerTag) cornerTag.classList.toggle('has-update', showEntry);
}

function cleanLegacyReleaseNotes(raw) {
  const lines = [];
  for (const line of String(raw || '').split(/\r?\n/)) {
    const trimmed = line.trim();
    if (!trimmed) continue;
    const body = trimmed.replace(/^[-*•]\s*/, '').trim();
    if (/^(test|chore|ci|docs|build|style)(\([^)]*\))?!?:/i.test(body)) continue;
    if (/^(Merge (branch|pull request)|Revert )/i.test(body)) continue;
    lines.push(trimmed);
  }
  return lines;
}

function normalizeUpdateItems(items) {
  if (!Array.isArray(items)) return [];
  return items.map(item => String(item ?? '').trim()).filter(Boolean);
}

function renderUpdateDetails(container, highlights, fallbackNotes) {
  if (!container) return;
  container.replaceChildren();
  const h = highlights && typeof highlights === 'object' ? highlights : null;
  const purpose = h ? String(h.purpose || '').trim() : '';

  if (purpose) {
    const section = document.createElement('section');
    section.className = 'update-detail-block update-detail-purpose';
    section.dataset.updateSection = 'purpose';
    const label = document.createElement('div');
    label.className = 'update-detail-label';
    label.textContent = '本次更新目的';
    const text = document.createElement('p');
    text.textContent = purpose;
    section.append(label, text);
    container.appendChild(section);
  }

  for (const [key, title] of UPDATE_HIGHLIGHT_SECTIONS) {
    const items = normalizeUpdateItems(h ? h[key] : null);
    if (!items.length) continue;
    const section = document.createElement('section');
    section.className = `update-detail-block update-detail-${key}`;
    section.dataset.updateSection = key;
    const label = document.createElement('div');
    label.className = 'update-detail-label';
    label.textContent = title;
    const list = document.createElement('ul');
    list.className = 'update-detail-list';
    for (const item of items) {
      const li = document.createElement('li');
      li.textContent = item;
      list.appendChild(li);
    }
    section.append(label, list);
    container.appendChild(section);
  }

  if (!container.childElementCount) {
    const cleanLines = cleanLegacyReleaseNotes(fallbackNotes);
    if (cleanLines.length) {
      const section = document.createElement('section');
      section.className = 'update-detail-block update-detail-legacy';
      section.dataset.updateSection = 'legacy';
      const label = document.createElement('div');
      label.className = 'update-detail-label';
      label.textContent = '更新内容';
      const plain = document.createElement('div');
      plain.className = 'update-detail-plain';
      plain.textContent = cleanLines.join('\n');
      section.append(label, plain);
      container.appendChild(section);
    }
  }
  container.hidden = !container.childElementCount;
}

function updateProgressCopy(snap) {
  const st = String(snap?.status || 'idle');
  const pct = Math.max(0, Math.min(100, Number(snap?.percent || 0)));
  const sizeStr = snap?.totalBytes > 0
    ? `${formatUpdateBytes(snap.downloadedBytes)} / ${formatUpdateBytes(snap.totalBytes)}`
    : formatUpdateBytes(snap?.downloadedBytes);
  return {
    pct,
    text: st === 'ready'
      ? `校验通过 (${sizeStr}) · SHA-256 ${String(snap?.verifiedSha256 || '').slice(0, 12)}`
      : `已下载 ${sizeStr} (${pct}%)`
  };
}

function renderUpdatePrompt(snap) {
  const modal = $('modalUpdatePrompt');
  if (!modal || modal.hidden || !snap) return;

  const st = String(snap.status || 'idle');
  const latest = normalizeUpdateVersion(snap.latestVersion);
  const current = normalizeUpdateVersion(snap.currentVersion);
  const progress = updateProgressCopy(snap);
  const titleEl = $('updatePromptTitle');
  const subEl = $('updatePromptSub');
  const promptIcon = modal.querySelector('.update-prompt-icon');

  if (titleEl) {
    if (st === 'available') titleEl.textContent = `发现新版本 v${latest}`;
    else if (st === 'downloading') titleEl.textContent = `正在下载 v${latest}`;
    else if (st === 'ready') titleEl.textContent = `新版本 v${latest} 已下载就绪`;
    else if (st === 'applying') titleEl.textContent = `正在安装 v${latest} 并重启…`;
    else if (st === 'error') titleEl.textContent = '更新未完成';
    else if (st === 'up_to_date') titleEl.textContent = `已是最新版本（v${current}）`;
    else titleEl.textContent = '版本更新';
  }
  if (promptIcon) promptIcon.textContent = (st === 'ready' || st === 'downloading') ? '↓' : '↑';
  if (subEl) {
    if (st === 'available') subEl.textContent = `当前版本 v${current} · 新版本已发布，可立即更新`;
    else if (st === 'downloading') subEl.textContent = '下载完成后会自动校验，期间可继续使用 ChorusCode';
    else if (st === 'ready') subEl.textContent = '下载与校验已完成，安装会重启应用并保留现有数据';
    else if (st === 'applying') subEl.textContent = '正在关闭应用并替换程序文件…';
    else if (st === 'error') subEl.textContent = snap.error || '下载没有完成，请重试';
    else subEl.textContent = snap.message || '';
  }

  renderUpdateDetails($('updatePromptDetails'), snap.highlights, snap.releaseNotes);

  const progressWrap = $('updatePromptProgressWrap');
  const progressFill = $('updatePromptProgressFill');
  const progressText = $('updatePromptProgressText');
  if (progressWrap && progressFill && progressText) {
    const showProgress = st === 'downloading' || st === 'ready';
    progressWrap.hidden = !showProgress;
    if (showProgress) {
      progressFill.style.width = `${progress.pct}%`;
      progressText.textContent = progress.text;
    }
  }

  const canAuto = snap.canAutoUpdate !== false;
  const blockedEl = $('updatePromptBlockedHint');
  if (blockedEl) {
    const showBlocked = !canAuto && !!snap.autoUpdateBlockedReason &&
      ['available', 'downloading', 'ready'].includes(st);
    blockedEl.hidden = !showBlocked;
    blockedEl.textContent = showBlocked ? snap.autoUpdateBlockedReason : '';
  }

  const primary = $('btnUpdatePromptPrimary');
  if (primary) {
    let action = 'check';
    let label = '检查更新';
    let disabled = false;
    if (st === 'downloading') {
      action = 'download';
      label = `下载中 ${progress.pct}%`;
      disabled = true;
    } else if (st === 'applying') {
      action = 'apply';
      label = '正在安装并重启…';
      disabled = true;
    } else if (st === 'ready') {
      action = 'apply';
      label = '立即安装并重启';
      disabled = !canAuto;
    } else if (st === 'available' || (st === 'error' && snap.downloadUrl)) {
      action = 'download';
      label = st === 'error' ? '重试下载' : '立即更新';
      disabled = !canAuto;
    } else if (st === 'error') {
      action = 'check';
      label = '重新检查';
    }
    primary.hidden = false;
    primary.disabled = disabled;
    primary.textContent = label;
    primary.dataset.updateAction = action;
  }
  const skip = $('btnUpdatePromptSkip');
  if (skip) skip.disabled = st === 'applying';
}

function maybeOpenStartupUpdatePrompt(snap) {
  // 启动检查遇到网络失败时保留待办，让本轮稍后的定时检查还能补上弹窗。
  if (!updateStartupPromptPending || !snap) return;
  const status = String(snap.status || '');
  if (status === 'error' || status === 'checking') return;
  if (!['available', 'ready'].includes(status)) {
    updateStartupPromptPending = false;
    return;
  }
  updateStartupPromptPending = false;
  if (isUpdateVersionSkipped(snap.latestVersion)) return;
  const modal = $('modalUpdatePrompt');
  if (!modal) return;
  modal.hidden = false;
  renderUpdatePrompt(snap);
}

function renderUpdateState(snap) {
  if (!snap) return;
  state.updateState = snap;
  pollUpdateStatus(snap);
  const st = String(snap.status || 'idle');
  const hasNew = hasNewUpdate(snap);
  const pill = $('btnUpdatePill');
  const titleEl = $('updateStatusTitle');
  const subEl = $('updateStatusSub');
  const checkBtn = $('btnCheckUpdate');
  const progWrap = $('updateProgressWrap');
  const progFill = $('updateProgressFill');
  const progText = $('updateProgressText');
  const notesBox = $('updateNotesBox');
  const blockedEl = $('updateBlockedHint');
  const dlBtn = $('btnDownloadUpdate');
  const applyBtn = $('btnApplyUpdate');
  const relBtn = $('btnOpenReleasePage');

  if (pill) {
    pill.hidden = !hasNew;
    pill.classList.toggle('is-ready', st === 'ready');
    if (st === 'ready') pill.textContent = `🔄 更新就绪 v${snap.latestVersion}`;
    else if (st === 'downloading') pill.textContent = `⬇ 下载中 ${snap.percent || 0}%`;
    else if (hasNew) pill.textContent = `⬆ 新版本 v${snap.latestVersion}`;
  }
  const cornerTag = $('cornerVersionTag');
  if (cornerTag) {
    const curVer = snap.currentVersion || state.systemInfo.version;
    cornerTag.textContent = `v${curVer}`;
    cornerTag.title = hasNew
      ? `当前 v${curVer} · 发现新版本 v${snap.latestVersion}（点击查看）`
      : `当前版本 v${curVer} · 点击检查更新`;
  }

  if (titleEl) {
    if (st === 'checking') titleEl.textContent = '正在检查 GitHub Releases…';
    else if (st === 'available') titleEl.textContent = `发现新版本 v${snap.latestVersion}（当前 v${snap.currentVersion}）`;
    else if (st === 'downloading') titleEl.textContent = `正在下载 v${snap.latestVersion}…`;
    else if (st === 'ready') titleEl.textContent = `新版本 v${snap.latestVersion} 已校验就绪`;
    else if (st === 'applying') titleEl.textContent = `正在安装 v${snap.latestVersion} 并重启…`;
    else if (st === 'up_to_date') titleEl.textContent = `已是最新版本（v${snap.currentVersion}）`;
    else if (st === 'error') titleEl.textContent = '更新检查或下载失败';
    else titleEl.textContent = `当前版本 v${snap.currentVersion}`;
  }
  if (subEl) {
    subEl.textContent = snap.message || snap.error || '点击右侧按钮检查 GitHub Releases 最新版本';
  }
  if (checkBtn) {
    checkBtn.disabled = st === 'checking' || st === 'downloading' || st === 'applying';
    checkBtn.textContent = st === 'checking' ? '检查中…' : '检查更新';
  }

  if (progWrap && progFill && progText) {
    const showProg = st === 'downloading' || st === 'ready';
    progWrap.hidden = !showProg;
    if (showProg) {
      const progress = updateProgressCopy(snap);
      progFill.style.width = `${progress.pct}%`;
      progText.textContent = progress.text;
    }
  }

  if (notesBox) renderUpdateDetails(notesBox, snap.highlights, snap.releaseNotes);

  if (blockedEl) {
    const showBlocked = hasNew && snap.canAutoUpdate === false && !!snap.autoUpdateBlockedReason;
    blockedEl.hidden = !showBlocked;
    blockedEl.textContent = showBlocked ? snap.autoUpdateBlockedReason : '';
  }

  if (dlBtn) {
    dlBtn.hidden = !(st === 'available' || (st === 'error' && !!snap.downloadUrl)) || snap.canAutoUpdate === false;
  }
  if (applyBtn) {
    applyBtn.hidden = st !== 'ready' || snap.canAutoUpdate === false;
    applyBtn.disabled = st === 'applying';
  }
  if (relBtn) {
    relBtn.hidden = !snap.releaseUrl;
  }
  syncUpdateAttentionDots();
  renderUpdatePrompt(snap);
}

let updateRequest;
async function checkAppUpdates({ silent = false, allowStartupPrompt = false } = {}) {
  const snap = await requestUpdate('check', silent);
  if (allowStartupPrompt) maybeOpenStartupUpdatePrompt(snap);
  return snap;
}

function requestUpdate(action, silent = false) {
  if (updateRequest) return updateRequest;
  const previous = state.updateState;
  if (action === 'check' && !silent && previous)
    renderUpdateState({ ...previous, status: 'checking', message: '正在检查 GitHub 最新版本…' });
  updateRequest = postJson('/api/update/' + action).then(snap => {
    renderUpdateState(snap);
    if (!silent) {
      if (snap.status === 'error') showToast(snap.error || '更新失败', 'error');
      else if (snap.status === 'available') showToast(`发现新版本 v${snap.latestVersion}`);
      else if (snap.status === 'ready') showToast(`新版本 v${snap.latestVersion} 已下载就绪`);
      else if (snap.status === 'up_to_date' || snap.status === 'applying') showToast(snap.message);
    }
    return snap;
  }).catch(err => {
    if (previous && state.updateState?.status === 'checking') renderUpdateState(previous);
    if (!silent && !err.reported) showToast(err.message || '更新失败', 'error');
    return null;
  }).finally(() => { updateRequest = null; });
  return updateRequest;
}

function handleUpdatePromptPrimary() {
  const primary = $('btnUpdatePromptPrimary');
  if (primary && !primary.disabled) requestUpdate(primary.dataset.updateAction || 'check');
}

function skipCurrentUpdateVersion() {
  const version = state.updateState?.latestVersion;
  if (!version) return;
  skipUpdateVersion(version);
  const modal = $('modalUpdatePrompt');
  if (modal) modal.hidden = true;
  syncUpdateAttentionDots();
}

function pollUpdateStatus(snapshot) {
  clearTimeout(updatePollTimer);
  if (!['checking', 'downloading', 'applying'].includes(snapshot.status)) return;
  updatePollTimer = setTimeout(async () => {
    try {
      const current = await api('/api/update/status');
      if (state.updateState !== snapshot) return;
      renderUpdateState(current);
      if (current.status === 'ready' && snapshot.status === 'downloading')
        showToast(`v${current.latestVersion} 下载校验完成，可在「关于与存储」中安装并重启`);
      else if (current.status === 'error') showToast(current.error || '更新失败', 'error');
    } catch {
      if (state.updateState === snapshot) pollUpdateStatus(snapshot);
    }
  }, snapshot.status === 'applying' ? 2000 : 400);
}

let autoUpdateTimer = null;

function scheduleAutoUpdateCheck({ immediateInitial = false } = {}) {
  if (autoUpdateTimer) {
    clearTimeout(autoUpdateTimer);
    autoUpdateTimer = null;
  }
  const raw = Number(state.settings?.updateCheckIntervalSeconds ?? 3600);
  if (!Number.isFinite(raw) || raw <= 0) return;
  const intervalMs = Math.max(5, Math.min(604800, Math.floor(raw))) * 1000;
  const delayMs = immediateInitial ? Math.min(2500, intervalMs) : intervalMs;
  const tick = async () => {
    autoUpdateTimer = null;
    const st = state.updateState?.status;
    if (!['checking', 'downloading', 'applying'].includes(st)) {
      await checkAppUpdates({ silent: true, allowStartupPrompt: updateStartupPromptPending });
    }
    const latestRaw = Number(state.settings?.updateCheckIntervalSeconds ?? 3600);
    if (Number.isFinite(latestRaw) && latestRaw > 0) {
      const nextMs = Math.max(5, Math.min(604800, Math.floor(latestRaw))) * 1000;
      autoUpdateTimer = setTimeout(tick, nextMs);
    }
  };
  autoUpdateTimer = setTimeout(tick, delayMs);
}

async function loadSettings() {
  state.settings = await api('/api/settings');
  if (!state.settings.defaultWorkspace) {
    const legacy = localStorage.getItem('ac_default_workspace') || '';
    state.settings.defaultWorkspace = legacy || state.settings.recentWorkspaces?.[0] || '';
  }
  state.heroMode = state.settings.defaultGroupMode || 'mention';
}

async function loadTeamRoleCatalog() {
  try {
    const items = await api('/api/team-roles');
    if (Array.isArray(items) && items.length > 0) {
      state.roleCatalog = items;
    }
  } catch {
    // Keep built-in fallback catalog
  }
}

async function loadPresets() {
  state.presets = await api('/api/presets');
  renderTeamQuickList();
  if (!$('heroView').hidden) renderHeroState();
}

function renderTeamIcons(t) {
  return (t.roles || []).slice(0, 3).map((r) => {
    const ag = state.agents.find((a) => a.id === r.agentId);
    return renderCliAvatarHtml({
      agentId: r.agentId,
      handle: ag?.handle || r.handle,
      name: ag?.name || r.roleTitle,
      color: ag?.color || '#6366F1',
      size: 16,
      circle: true,
      active: false
    });
  }).join('');
}

function renderTeamQuickList() {
  const el = $('teamQuickList');
  if (!el) return;
  if (!state.presets || state.presets.length === 0) {
    el.innerHTML = emptyStateHtml('暂无团队，点击右上角创建', 'padding:4px 2px;');
    return;
  }
  el.innerHTML = state.presets.map((t) => {
    const iconsHtml = renderTeamIcons(t);
    return `<div class="team-quick-item" data-launch-team="${escapeHtml(t.id)}" role="button" tabindex="0" title="点击直接用此团队发起群聊草稿">` +
      `<div class="team-quick-meta">` +
        `<div class="team-quick-name" style="display:flex;align-items:center;gap:6px;"><span style="display:inline-flex;gap:3px;flex-shrink:0;">${iconsHtml}</span><span style="min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;">${escapeHtml(t.name)}</span></div>` +
        `<div class="team-quick-sub">${escapeHtml(MODE_LABELS[t.groupMode] || t.groupMode)} · ${(t.roles || []).length}人</div>` +
      `</div>` +
      `<button class="btn btn-secondary btn-xs" data-launch-team="${escapeHtml(t.id)}" type="button">开聊</button>` +
    `</div>`;
  }).join('');
}

function formatAgentOptionLabel(a) {
  if (!a) return '';
  if (a.authStatus === 'logged_out') return `${a.name} (⚠ ${a.supportsNativeLogin === false ? '未配置 API Key' : '未登录'})`;
  if (a.authStatus === 'custom_api') return `${a.name} (API直连)`;
  return a.name;
}

function renderAuthWarningStrip(stripEl, agent) {
  if (!stripEl) return;
  const isRelay = isModelProvider(agent);
  const missingModel = isRelay && !String(agent.defaultModel || agent.cliDefaultModel || '').trim() && !(agent.availableModels?.length);
  if (!agent || (!isRelay && agent.authStatus !== 'logged_out' && !missingModel)) {
    stripEl.hidden = true;
    stripEl.innerHTML = '';
    return;
  }
  stripEl.hidden = false;
  const supportsLogin = !isRelay && agent.supportsNativeLogin !== false;
  const msg = isRelay
    ? `<strong>${escapeHtml(agent.name)}</strong> 是「模型提供方」，不再作为独立无工具智能体运行；请在上方改选本地 CLI（如 Codex / Claude Code / DeepSeek Harness 等），并在模型列表中选用该提供方的模型。`
    : (supportsLogin
      ? `<strong>${escapeHtml(agent.name)}</strong> 当前尚未登录原生 CLI，也未配置 API Key，直接发送可能会失败。`
      : `<strong>${escapeHtml(agent.name)}</strong> 请先配置 API Key。`);
  stripEl.innerHTML =
    `<span>⚠️ ${msg}</span>` +
    `<span class="auth-warn-actions">` +
      (supportsLogin ? `<button class="btn btn-secondary btn-xs" data-quick-login="${escapeHtml(agent.id)}" type="button">🔑 立即原生登录</button>` : '') +
      `<button class="btn btn-ghost btn-xs" data-quick-config-agent="${escapeHtml(agent.id)}" type="button">⚙ ${isRelay ? '前往模型提供方配置' : '配置 API Key'}</button>` +
    `</span>`;
}

const COLLAPSED_WS_KEY = 'choruscode:collapsed-workspaces:v1';
const TEAMS_COLLAPSED_KEY = 'choruscode:teams-collapsed:v1';

function readCollapsedWorkspaces() {
  try {
    const raw = JSON.parse(localStorage.getItem(COLLAPSED_WS_KEY) || '[]');
    return new Set(Array.isArray(raw) ? raw.map((x) => String(x).toLowerCase()) : []);
  } catch { return new Set(); }
}

const collapsedWorkspaces = readCollapsedWorkspaces();
let teamsCollapsed = (() => {
  try { return localStorage.getItem(TEAMS_COLLAPSED_KEY) === '1'; } catch { return false; }
})();

function saveCollapsedWorkspaces() {
  try { localStorage.setItem(COLLAPSED_WS_KEY, JSON.stringify([...collapsedWorkspaces])); } catch {}
}

let creatingWsCategory = false;
let wsDragState = null;
// Send edits in order and merge the server response only into fields untouched during the request.
let settingsWrite = Promise.resolve();
function persistSettings(patch = {}) {
  settingsWrite = settingsWrite.catch(() => {}).then(async () => {
    const before = { ...state.settings };
    const changes = typeof patch === 'function' ? patch(before) : patch;
    const saved = await api('/api/settings', { method: 'PATCH', body: JSON.stringify(changes) });
    for (const [key, value] of Object.entries(saved)) {
      if (key === 'defaultWorkspace' && !value && !Object.hasOwn(changes, key)) continue;
      if (state.settings[key] === before[key]) state.settings[key] = value;
    }
  });
  return settingsWrite;
}

let pendingCategories = null;

function getNormalizedWorkspaceCategories() {
  const raw = pendingCategories ?? state.settings?.workspaceCategories;
  const cats = [];
  const seenIds = new Set();
  const seenPaths = new Set();
  function addPath(paths, rawPath) {
    const path = String(rawPath || '').trim();
    const key = path.toLowerCase();
    if (!key || seenPaths.has(key)) return;
    seenPaths.add(key);
    paths.push(path);
  }

  for (const item of Array.isArray(raw) ? raw : []) {
    const rawId = String(item?.id || '').trim();
    const isDefault = !!item?.isDefault || rawId.toLowerCase() === DEFAULT_WS_CATEGORY_ID;
    const id = isDefault ? DEFAULT_WS_CATEGORY_ID : rawId;
    const name = isDefault ? DEFAULT_WS_CATEGORY_NAME : String(item?.name || '').trim();
    if (!id || !name || seenIds.has(id.toLowerCase())) continue;
    seenIds.add(id.toLowerCase());
    const workspacePaths = [];
    if (Array.isArray(item.workspacePaths)) item.workspacePaths.forEach(p => addPath(workspacePaths, p));
    cats.push({ id, name, isDefault, collapsed: !!item.collapsed, workspacePaths });
  }

  let projects = cats.find(c => c.isDefault);
  if (!projects) {
    projects = { id: DEFAULT_WS_CATEGORY_ID, name: DEFAULT_WS_CATEGORY_NAME, isDefault: true, collapsed: false, workspacePaths: [] };
    cats.push(projects);
  }
  const include = path => addPath(projects.workspacePaths, path);
  include(state.heroWorkspace);
  include(state.settings?.defaultWorkspace);
  (state.settings?.recentWorkspaces || []).forEach(include);
  (state.conversations || []).forEach(item => include(item.conversation?.workspacePath));
  return cats;
}

function getKnownWorkspaces(categories = getNormalizedWorkspaceCategories()) {
  return categories.flatMap(cat => cat.workspacePaths);
}

// Keep drag feedback immediate. Only the newest pending edit can roll back the displayed tree.
async function persistWorkspaceCategories(cats, success, retryName) {
  pendingCategories = cats;
  renderConversationLists();
  try {
    await persistSettings({ workspaceCategories: cats });
    if (success) showToast(success);
    return true;
  } catch (error) {
    if (!error.reported) showToast(error.message, 'error');
    if (pendingCategories === cats) {
      pendingCategories = null;
      if (retryName) creatingWsCategory = true;
      renderConversationLists();
      if (retryName) $('wsCatCreateInput').value = retryName;
    }
    return false;
  } finally {
    if (pendingCategories === cats) pendingCategories = null;
  }
}

function saveWorkspaceCategory(rawName, catId = null) {
  const name = String(rawName || '').trim();
  const cats = getNormalizedWorkspaceCategories();
  if (!name || cats.some(c => c.id !== catId && c.name.toLowerCase() === name.toLowerCase())) {
    showToast(name ? `分类「${name}」已存在` : '分类名称不能为空', 'error');
    if (catId) renderConversationLists();
    return false;
  }
  if (catId) {
    const target = cats.find(c => c.id === catId);
    if (!target || target.isDefault) return false;
    target.name = name;
    return persistWorkspaceCategories(cats, `分类已重命名为「${name}」`);
  }
  const id = `cat_${crypto.randomUUID?.().replace(/-/g, '').slice(0, 8) || Date.now()}`;
  cats.splice(cats.findIndex(c => c.isDefault), 0, { id, name, isDefault: false, collapsed: false, workspacePaths: [] });
  creatingWsCategory = false;
  return persistWorkspaceCategories(cats, `已创建分类「${name}」`, name);
}

async function deleteWorkspaceCategory(catId) {
  const cats = getNormalizedWorkspaceCategories();
  const idx = cats.findIndex((c) => c.id === catId);
  if (idx < 0) return;
  const target = cats[idx];
  if (target.isDefault) {
    showToast('系统内置「项目」分类不可删除', 'error');
    return;
  }
  cats.find(c => c.isDefault).workspacePaths.push(...target.workspacePaths);
  cats.splice(idx, 1);
  return persistWorkspaceCategories(cats, `已删除分类「${target.name}」，工作区已移回「${DEFAULT_WS_CATEGORY_NAME}」`);
}

async function moveWorkspaceToCategory(wsPath, targetCatId, anchorWsPath = null, placeAfter = false) {
  const clean = String(wsPath || '').trim();
  if (!clean) return;
  const cats = getNormalizedWorkspaceCategories();
  const targetCat = cats.find((c) => c.id === targetCatId);
  if (!targetCat) return;

  const cleanKey = clean.toLowerCase();
  let canonical = clean;
  for (const c of cats) {
    const idx = c.workspacePaths.findIndex((p) => p.toLowerCase() === cleanKey);
    if (idx >= 0) {
      canonical = c.workspacePaths[idx];
      c.workspacePaths.splice(idx, 1);
    }
  }

  targetCat.collapsed = false;
  const anchorKey = anchorWsPath?.toLowerCase();
  const anchor = targetCat.workspacePaths.findIndex(p => p.toLowerCase() === anchorKey);
  const position = anchor < 0 ? targetCat.workspacePaths.length : anchor + Number(placeAfter);
  targetCat.workspacePaths.splice(position, 0, canonical);
  return persistWorkspaceCategories(cats);
}

async function reorderWorkspaceCategory(dragCatId, targetCatId, placeAfter = false) {
  if (!dragCatId || !targetCatId || dragCatId === targetCatId) return;
  const cats = getNormalizedWorkspaceCategories();
  const fromIdx = cats.findIndex((c) => c.id === dragCatId);
  if (fromIdx < 0) return;
  const [moved] = cats.splice(fromIdx, 1);
  const targetIdx = cats.findIndex((c) => c.id === targetCatId);
  if (targetIdx < 0) cats.push(moved);
  else cats.splice(placeAfter ? targetIdx + 1 : targetIdx, 0, moved);

  return persistWorkspaceCategories(cats);
}

async function toggleWorkspaceCategoryCollapsed(catId) {
  const cats = getNormalizedWorkspaceCategories();
  const target = cats.find((c) => c.id === catId);
  if (!target) return;
  target.collapsed = !target.collapsed;
  return persistWorkspaceCategories(cats);
}

function isCurrentRoomWorkspaceLocked() {
  if (state.draftRoom) return false;
  const d = state.detail;
  if (!d?.conversation) return false;
  return (Array.isArray(d.messages) && d.messages.length > 0) || !!d.conversation.worktreePath || state.isRunning;
}

async function saveWorkspace(path, action) {
  path = String(path || '').trim();
  if (!path) return false;
  const key = path.toLowerCase();
  const matches = value => String(value || '').trim().toLowerCase() === key;
  const remove = action === 'remove';
  let fallback;
  try {
    await persistSettings(settings => {
      const recent = (settings.recentWorkspaces || []).filter(p => !matches(p));
      const patch = { recentWorkspaces: remove ? recent : [path, ...recent].slice(0, 20) };
      if (remove) {
        const children = state.conversations.filter(item => matches(item.conversation?.workspacePath));
        if (children.length) throw new Error(`该工作区下仍有 ${children.length} 个会话，请先删除会话后再移除工作区`);
        patch.workspaceCategories = getNormalizedWorkspaceCategories().map(cat => ({
          ...cat, workspacePaths: cat.workspacePaths.filter(p => !matches(p))
        }));
        fallback = getKnownWorkspaces(patch.workspaceCategories)[0] || '';
        if (matches(settings.defaultWorkspace)) patch.defaultWorkspace = fallback;
      } else if (action === 'add') {
        const cats = getNormalizedWorkspaceCategories();
        if (!getKnownWorkspaces(cats).some(matches)) {
          const projects = cats.find(c => c.isDefault);
          projects.collapsed = false;
          projects.workspacePaths.push(path);
          patch.workspaceCategories = cats;
        }
        if (!settings.defaultWorkspace) patch.defaultWorkspace = path;
      } else if (action === 'default') {
        patch.defaultWorkspace = path;
      }
      return patch;
    });
  } catch (error) {
    if (!error.reported) showToast(error.message, 'error');
    return false;
  }

  collapsedWorkspaces.delete(key);
  saveCollapsedWorkspaces();
  if (action === 'recent') return true;
  if (remove) {
    if (matches(state.heroWorkspace)) state.heroWorkspace = fallback;
    if (matches(state.draftRoom?.workspacePath)) state.draftRoom.workspacePath = fallback;
  } else if (action === 'default' || (action === 'add' && !state.heroWorkspace)) {
    state.heroWorkspace = path;
  }
  renderConversationLists();
  if (!$('heroView').hidden) renderHeroState();
  else if (state.draftRoom) renderDraftRoom();
  else updateWorkspaceBreadcrumb();
  return true;
}

async function addWorkspaceToSidebar(path) {
  if (await saveWorkspace(path, 'add')) showToast(`已添加工作区「${basename(path)}」`);
}

async function removeWorkspaceFromSidebar(path) {
  if (await saveWorkspace(path, 'remove')) showToast(`已移除工作区「${basename(path)}」`);
}

let wsPopoverScope = null;

function closeWorkspacePopover() {
  const pop = $('workspacePopover');
  if (pop) pop.hidden = true;
  wsPopoverScope = null;
}

async function applyWorkspaceSelection(path, scope) {
  const clean = String(path || '').trim();
  if (!clean) return;
  if (scope === 'draft' && state.draftRoom) {
    const draft = state.draftRoom;
    if (!await saveWorkspace(clean, 'recent') || draft !== state.draftRoom) return;
    state.draftRoom.workspacePath = clean;
    renderConversationLists();
    renderDraftRoom();
    showToast(`当前草稿工作区已设为 ${basename(clean)}`);
    return;
  }
  if (scope === 'active' && state.activeId && state.detail?.conversation) {
    if (isCurrentRoomWorkspaceLocked()) {
      showToast('对话已开始，当前工作区已锁定；如需切换请在左侧工作区新建对话', 'error');
      return;
    }
    if (clean.toLowerCase() === (state.detail.conversation.workspacePath || '').toLowerCase()) return;
    const id = state.activeId;
    const updated = await api(`/api/conversations/${id}`, {
      method: 'PATCH', body: JSON.stringify({ workspacePath: clean })
    });
    if (id !== state.activeId) return;
    state.detail.conversation = updated;
    await saveWorkspace(clean, 'recent');
    if (id !== state.activeId) return;
    await loadConversations();
    renderActiveConversation();
    const shell = $('appShell');
    if (!shell.classList.contains('drawer-collapsed') && getActiveWorkbenchKind() === 'git') {
      loadGitDiff();
    }
    showToast(`当前会话工作目录已改为 ${basename(clean)}`);
    return;
  }
  if (await saveWorkspace(clean, 'default')) showToast(`默认工作目录已设为 ${basename(clean)}`);
}

function openWorkspacePopover(anchorEl, scope) {
  closePermPopover();
  const pop = $('workspacePopover');
  if (!pop || !anchorEl) return;
  if (scope === 'active' && isCurrentRoomWorkspaceLocked()) {
    closeWorkspacePopover();
    showToast('对话已开始，当前工作区已锁定；如需切换请在左侧工作区新建对话');
    return;
  }
  if (!pop.hidden && wsPopoverScope === scope) {
    closeWorkspacePopover();
    return;
  }
  closeActiveCselect();
  closeRosterModelPopover();
  wsPopoverScope = scope;
  const known = getKnownWorkspaces();
  const activeWs = scope === 'draft' ? (state.draftRoom?.workspacePath || state.settings.defaultWorkspace)
    : scope === 'active' ? (state.detail?.conversation?.workspacePath || state.settings.defaultWorkspace)
    : (state.heroWorkspace || state.settings.defaultWorkspace);

  const scopeTitle = scope === 'draft' ? '切换当前草稿工作区（与左侧严格同步）'
    : scope === 'active' ? '切换当前空会话工作区（与左侧严格同步）'
    : '选择 / 切换项目工作区（与左侧严格同步）';

  pop.innerHTML =
    `<div class="ws-popover-title">${escapeHtml(scopeTitle)}</div>` +
    (known.length > 0
      ? known.map((ws) => {
          const key = ws.toLowerCase();
          const isCur = activeWs && key === activeWs.toLowerCase();
          const isDef = state.settings.defaultWorkspace && key === state.settings.defaultWorkspace.toLowerCase();
          const cnt = (state.conversations || []).filter((x) => (x.conversation?.workspacePath || '').trim().toLowerCase() === key).length;
          return `<button class="ws-popover-item ${isCur ? 'active' : ''}" data-pick-ws-path="${escapeHtml(ws)}" type="button">` +
            `<div class="ws-popover-name"><span>📁 ${escapeHtml(basename(ws))} <span style="opacity:0.6;font-weight:400;font-size:11px;">(${cnt})</span></span>` +
              (isCur ? `<span class="recipe-cat-badge">当前</span>` : '') +
              (isDef && !isCur ? `<span class="recipe-cat-badge">默认</span>` : '') +
            `</div>` +
            `<div class="ws-popover-path">${escapeHtml(ws)}</div>` +
          `</button>`;
        }).join('')
      : `<div class="rc-desc" style="padding:6px 8px;">暂无已添加的工作区</div>`) +
    `<div class="ws-popover-sep"></div>` +
    `<button class="ws-popover-item" data-pick-ws-browse="1" type="button">` +
      `<div class="ws-popover-name">📂 添加 / 浏览新的工作区文件夹…</div>` +
      `<div class="ws-popover-path">添加后会同步出现在左侧「工作区」树与本下拉框中</div>` +
    `</button>`;

  pop.hidden = false;
  const rect = anchorEl.getBoundingClientRect();
  const popW = Math.min(340, window.innerWidth - 16);
  const popH = Math.min(360, pop.scrollHeight || 220);
  const spaceBelow = window.innerHeight - rect.bottom - 10;
  const top = spaceBelow >= popH || spaceBelow >= rect.top
    ? Math.min(window.innerHeight - popH - 8, rect.bottom + 5)
    : Math.max(8, rect.top - popH - 5);
  const left = Math.min(window.innerWidth - popW - 8, Math.max(8, rect.left));
  pop.style.top = `${top}px`;
  pop.style.left = `${left}px`;
  pop.style.width = `${popW}px`;
}

function applyAppearanceSettings() {
  document.body.classList.toggle('no-glow', state.settings.accentGlow === false);
  document.body.classList.toggle('compact-messages', !!state.settings.compactMessages);
  updateWorkspaceBreadcrumb();
  updatePermissionPills();
  updateEffortPills();
}

const REASONING_LEVEL_META = [
  { id: 'auto', label: '自动', shortLabel: '自动', badge: 'auto', glow: '#818cf8', fillA: '#4f46e5', fillB: '#818cf8' },
  { id: 'minimal', label: '极简', shortLabel: 'Min', badge: 'minimal', glow: '#64748b', fillA: '#475569', fillB: '#94a3b8' },
  { id: 'low', label: '低', shortLabel: 'Low', badge: 'low', glow: '#38bdf8', fillA: '#0284c7', fillB: '#38bdf8' },
  { id: 'medium', label: '中', shortLabel: 'Med', badge: 'medium', glow: '#2dd4bf', fillA: '#0d9488', fillB: '#2dd4bf' },
  { id: 'high', label: '高', shortLabel: 'High', badge: 'high', glow: '#a78bfa', fillA: '#7c3aed', fillB: '#a78bfa' },
  { id: 'xhigh', label: '极高', shortLabel: 'XHigh', badge: 'xhigh', glow: '#f472b6', fillA: '#db2777', fillB: '#f472b6' },
  { id: 'max', label: '最大', shortLabel: 'Max', badge: 'max', glow: '#f59e0b', fillA: '#ea580c', fillB: '#fbbf24' },
  { id: 'ultra', label: '极限', shortLabel: 'Ultra', badge: 'ultra', glow: '#fb7185', fillA: '#e11d48', fillB: '#fda4af' },
];
const EFFORT_ZH_NAMES = {
  auto: '自动 (Auto)',
  minimal: '极简 (Minimal)',
  low: '低 (Low)',
  medium: '中 (Medium)',
  high: '高 (High)',
  xhigh: '极高 (Extra High)',
  max: '最大 (Max)',
  ultra: '极限 (Ultra)'
};

function shortEffortLabel(effortId) {
  const norm = normalizeEffortId(effortId);
  if (norm === 'auto') return '';
  return REASONING_LEVEL_META.find((m) => m.id === norm)?.shortLabel || norm;
}

function getRememberedModelEffort(agent, modelId) {
  const saved = savedModelEffort(state.settings, agent, modelId);
  if (saved || !agent) return saved;
  const model = modelId || agent.defaultModel || agent.cliDefaultModel;
  return parseProviderModelRoute(model) ? '' : splitModelEffortSuffix(model).tag || '';
}

async function rememberModelDefaultEffort(agent, modelId, effortId) {
  const baseKey = modelEffortKey(agent?.id, modelId);
  if (!baseKey) return;
  const norm = normalizeEffortId(effortId);
  try {
    const exactKey = `${agent.id}::${modelId}`.toLowerCase();
    await persistSettings({ modelDefaultEfforts: { [exactKey]: 'auto', [baseKey]: norm } });
  } catch (error) {
    if (!error.reported) showToast(error.message, 'error');
  }
}

function getAgentSupportedEfforts(agent, explicitModelId) {
  return resolveModelEfforts(agent, explicitModelId, state.agents);
}

function resolveEffortPreviewForAgent(agent, modelId, requested) {
  const req = normalizeEffortId(requested);
  if (req === 'auto') return { resolved: 'auto', degraded: false, unsupported: false, dynamic: false };
  const cap = getAgentSupportedEfforts(agent, modelId);
  if (cap.mode === 'dynamic') return { resolved: req, degraded: false, unsupported: false, dynamic: true };
  if (cap.mode === 'none' || !cap.levels.length) return { resolved: null, degraded: false, unsupported: true, dynamic: false };

  const sorted = REASONING_ORDER.filter((x) => cap.levels.includes(x));
  if (sorted.includes(req)) return { resolved: req, degraded: false, unsupported: false, dynamic: false };
  const reqRank = REASONING_ORDER.indexOf(req);
  let candidate = null;
  for (const lv of sorted) {
    if (REASONING_ORDER.indexOf(lv) <= reqRank) candidate = lv;
  }
  return {
    resolved: candidate || sorted[0],
    degraded: true,
    unsupported: false,
    dynamic: false,
  };
}

function updateEffortPills() {
  const cur = normalizeEffortId(state.settings?.reasoningEffort);
  const meta = REASONING_LEVEL_META.find((m) => m.id === cur) || REASONING_LEVEL_META[0];
  const text = `🧠 思考·${meta.shortLabel}`;
  for (const btn of document.querySelectorAll('[data-open-effort]')) {
    btn.classList.toggle('active', cur !== 'auto');
    if (btn.textContent !== text) btn.textContent = text;
  }
}

function buildEffortMappingRowsHtml(requested) {
  const targets = [];
  const isGroup = state.detail?.conversation?.kind === 'group' || state.draftRoom?.kind === 'group';
  if (isGroup) {
    const members = state.detail?.members || state.draftRoom?.members || [];
    for (const m of members) {
      const a = state.agents.find((x) => x.id === m.agentId);
      const mdl = m.modelOverride || a?.defaultModel || a?.cliDefaultModel || '默认';
      const roleDef = m.reasoningEffortOverride || getRememberedModelEffort(a, mdl);
      targets.push({
        label: `@${m.effectiveHandle || m.memberHandle || m.agentHandle} · ${shortModelLabel(mdl)}`,
        agent: a,
        modelId: mdl,
        memberDefault: roleDef,
      });
    }
  } else {
    const m0 = state.detail?.members?.[0] || state.draftRoom?.members?.[0];
    const agentId = m0?.agentId || $('heroDirectAgent')?.value || $('directChatAgentSelect')?.value || state.agents[0]?.id;
    const a = state.agents.find((x) => x.id === agentId);
    const mdl = m0?.modelOverride || (!m0 ? $('heroDirectModel')?.value : '') || a?.defaultModel || a?.cliDefaultModel || '默认';
    const roleDef = m0 ? (m0.reasoningEffortOverride || getRememberedModelEffort(a, mdl)) : (state.heroDirectEffort || getRememberedModelEffort(a, mdl));
    if (a) {
      targets.push({ label: `${a.name} · ${shortModelLabel(mdl)}`, agent: a, modelId: mdl, memberDefault: roleDef });
    }
  }

  if (!targets.length) {
    return `<div class="effort-map-row"><span class="effort-map-name">所有已探测智能体</span><span class="effort-map-val">自动适配</span></div>`;
  }

  return targets.map((t) => {
    let badgeText = '自动';
    let cls = '';
    if (requested === 'auto') {
      if (t.memberDefault) {
        const resolved = resolveEffortPreviewForAgent(t.agent, t.modelId, t.memberDefault);
        badgeText = resolved.unsupported
          ? '按模型默认运行'
          : `已选默认 · ${shortEffortLabel(resolved.resolved || t.memberDefault)}`;
      } else {
        badgeText = '跟随 CLI 默认';
      }
    } else {
      const r = resolveEffortPreviewForAgent(t.agent, t.modelId, requested);
      if (r.unsupported) {
        badgeText = '不支持 · 按默认运行';
        cls = ' unsupported';
      } else if (r.dynamic) {
        badgeText = `${r.resolved} (ACP 协商)`;
      } else if (r.degraded) {
        badgeText = `${r.resolved} (由 ${requested} 降级)`;
        cls = ' degraded';
      } else {
        badgeText = r.resolved;
      }
    }
    return `<div class="effort-map-row"><span class="effort-map-name" title="${escapeHtml(t.label)}">${escapeHtml(t.label)}</span><span class="effort-map-val${cls}">${escapeHtml(badgeText)}</span></div>`;
  }).join('');
}

function effortMapBoxInnerHtml(requested) {
  const label = requested === 'auto' ? '当前会话各角色默认档位（来自模型级联选择）：' : '当前会话各角色全局覆写生效档位：';
  return `<div class="effort-map-label">${escapeHtml(label)}</div>` + buildEffortMappingRowsHtml(requested);
}

let effortCylinderRafId = 0;

function stopEffortCylinderLoop() {
  if (effortCylinderRafId) {
    cancelAnimationFrame(effortCylinderRafId);
    effortCylinderRafId = 0;
  }
}

function closeEffortPopover() {
  stopEffortCylinderLoop();
  const pop = $('effortPopover');
  if (!pop) return;
  pop.hidden = true;
  pop.replaceChildren();
  delete pop._syncCylinder;
}

function renderEffortPopoverContent(requested) {
  const pop = $('effortPopover');
  if (!pop) return;
  stopEffortCylinderLoop();
  const idx = Math.max(0, REASONING_LEVEL_META.findIndex((m) => m.id === requested));
  const meta = REASONING_LEVEL_META[idx];
  pop.innerHTML =
    `<div class="effort-pop-head">` +
      `<span class="effort-pop-title">🧠 思考强度（自适应多模型）</span>` +
      `<span class="effort-pop-head-right">` +
        `<button type="button" class="effort-pop-reset" data-effort-pick="auto"${requested === 'auto' ? ' hidden' : ''}>恢复自动</button>` +
        `<span id="effortPopCurBadge" class="effort-pop-cur">${escapeHtml(meta.label)} (${escapeHtml(meta.badge)})</span>` +
      `</span>` +
    `</div>` +
    `<div id="effortCylinderStage" class="effort-cylinder-stage" role="slider" tabindex="0" aria-label="全局思考强度能量柱" aria-valuemin="0" aria-valuemax="${REASONING_LEVEL_META.length - 1}" aria-valuenow="${idx}">` +
      `<canvas id="effortCylinderCanvas" class="effort-cylinder-canvas"></canvas>` +
    `</div>` +
    `<div class="effort-ticks">${REASONING_LEVEL_META.map((m) => `<button type="button" class="effort-tick-btn${m.id === requested ? ' selected' : ''}" data-effort-pick="${m.id}">${escapeHtml(m.label)}</button>`).join('')}</div>` +
    `<div class="effort-map-box">${effortMapBoxInnerHtml(requested)}</div>`;
}

let pendingEffortSave;
async function saveReasoningEffort(levelId) {
  const norm = normalizeEffortId(levelId);
  if (!pendingEffortSave && norm === state.settings.reasoningEffort) return;
  const saving = persistSettings({ reasoningEffort: norm });
  pendingEffortSave = saving;
  try {
    await saving;
  } catch (error) {
    if (!error.reported) showToast(error.message, 'error');
  } finally {
    if (pendingEffortSave === saving) {
      pendingEffortSave = null;
      updateEffortPills();
      if (norm !== state.settings.reasoningEffort) $('effortPopover')?._syncCylinder?.(state.settings.reasoningEffort);
    }
  }
}

function mountEffortNebulaCylinder(initialRequested) {
  const stage = $('effortCylinderStage');
  const canvas = $('effortCylinderCanvas');
  const pop = $('effortPopover');
  if (!stage || !canvas || !pop) return;

  const ctx = canvas.getContext('2d');
  if (!ctx) return;

  let activeLevelId = normalizeEffortId(initialRequested);
  let activeIdx = Math.max(0, REASONING_LEVEL_META.findIndex((m) => m.id === activeLevelId));
  let width = 340;
  let height = 76;
  let targetRatio = Math.max(0.06, activeIdx / (REASONING_LEVEL_META.length - 1));
  let currentRatio = targetRatio;
  let velocity = 0;
  let isDragging = false;
  let hoverRatio = null;

  const particles = [];
  const motes = Array.from({ length: 40 }, () => ({
    u: Math.random(),
    v: (Math.random() - 0.5) * 24,
    speed: 0.0014 + Math.random() * 0.0036,
    r: 0.65 + Math.random() * 1.15,
    alpha: 0.22 + Math.random() * 0.58,
    tail: 3 + Math.random() * 5.5
  }));

  const resize = () => {
    const rect = stage.getBoundingClientRect();
    width = Math.max(240, rect.width || 350);
    height = rect.height || 76;
    const dpr = Math.max(1, window.devicePixelRatio || 1);
    canvas.width = Math.round(width * dpr);
    canvas.height = Math.round(height * dpr);
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
  };
  resize();

  const burstSparks = (count, color) => {
    const pad = 16;
    const trackW = Math.max(80, width - pad * 2);
    const fx = pad + trackW * currentRatio;
    const cy = height / 2;
    for (let i = 0; i < count; i++) {
      const ang = Math.random() * Math.PI * 2;
      const spd = 0.7 + Math.random() * 2.8;
      particles.push({
        x: fx + (Math.random() - 0.5) * 8,
        y: cy + (Math.random() - 0.5) * 20,
        vx: Math.cos(ang) * spd,
        vy: Math.sin(ang) * spd - 0.35,
        color: Math.random() < 0.35 ? '#ffffff' : color,
        size: 0.9 + Math.random() * 1.4,
        life: 18 + Math.random() * 18,
        maxLife: 36
      });
    }
  };

  const previewLevel = (nextId, burst = false) => {
    const norm = normalizeEffortId(nextId);
    const idx = Math.max(0, REASONING_LEVEL_META.findIndex((m) => m.id === norm));
    const meta = REASONING_LEVEL_META[idx];
    const changed = norm !== activeLevelId;
    activeLevelId = norm;
    activeIdx = idx;
    targetRatio = Math.max(0.06, idx / (REASONING_LEVEL_META.length - 1));
    stage.setAttribute('aria-valuenow', String(idx));
    if (changed || burst) burstSparks(changed ? 20 : 10, meta.glow);

    if (!changed) return;
    pop.querySelector('.effort-pop-reset').hidden = norm === 'auto';
    const badgeEl = $('effortPopCurBadge');
    if (badgeEl) badgeEl.textContent = `${meta.label} (${meta.badge})`;
    pop.querySelectorAll('.effort-tick-btn').forEach((b) => b.classList.toggle('selected', b.dataset.effortPick === norm));
    const mapBox = pop.querySelector('.effort-map-box');
    if (mapBox) mapBox.innerHTML = effortMapBoxInnerHtml(norm);
  };

  const ratioToId = (r) => {
    const idx = Math.max(0, Math.min(REASONING_LEVEL_META.length - 1, Math.round(r * (REASONING_LEVEL_META.length - 1))));
    return REASONING_LEVEL_META[idx].id;
  };

  const applyPointer = (clientX, burst = false) => {
    const rect = stage.getBoundingClientRect();
    const trackW = Math.max(80, rect.width - 32);
    hoverRatio = Math.max(0, Math.min(1, (clientX - rect.left - 16) / trackW));
    if (isDragging) {
      previewLevel(ratioToId(hoverRatio), burst);
      targetRatio = Math.max(0.05, hoverRatio);
    }
  };

  stage.onpointerdown = (e) => {
    isDragging = true;
    stage.setPointerCapture(e.pointerId);
    applyPointer(e.clientX, true);
  };
  stage.onpointermove = e => applyPointer(e.clientX);
  stage.onpointercancel = () => {
    isDragging = false;
    hoverRatio = null;
    previewLevel(state.settings.reasoningEffort);
  };
  stage.onpointerup = () => {
    if (!isDragging) return;
    isDragging = false;
    targetRatio = Math.max(0.06, activeIdx / (REASONING_LEVEL_META.length - 1));
    burstSparks(14, REASONING_LEVEL_META[activeIdx].glow);
    saveReasoningEffort(activeLevelId);
  };
  stage.onpointerleave = () => {
    if (!isDragging) hoverRatio = null;
  };
  const step = (e, delta) => {
    e.preventDefault();
    const next = REASONING_LEVEL_META[activeIdx + delta];
    if (!next) return;
    previewLevel(next.id, true);
    saveReasoningEffort(next.id);
  };
  stage.onwheel = e => step(e, e.deltaY < 0 || e.deltaX > 0 ? 1 : -1);
  stage.onkeydown = e => {
    if (e.key === 'ArrowRight' || e.key === 'ArrowUp') step(e, 1);
    if (e.key === 'ArrowLeft' || e.key === 'ArrowDown') step(e, -1);
  };

  pop._syncCylinder = (lvlId) => previewLevel(lvlId, true);

  const drawFrame = (ts) => {
    if (pop.hidden) {
      effortCylinderRafId = 0;
      return;
    }
    const t = ts * 0.001;
    const meta = REASONING_LEVEL_META[activeIdx] || REASONING_LEVEL_META[0];
    const diff = targetRatio - currentRatio;
    velocity = velocity * 0.72 + diff * 0.28;
    currentRatio += velocity;

    ctx.clearRect(0, 0, width, height);

    const pad = 16;
    const trackW = Math.max(80, width - pad * 2);
    const cylH = 40;
    const cylY = (height - cylH) / 2;
    const radius = cylH / 2;
    const fillW = Math.max(cylH * 0.78, trackW * currentRatio);
    const frontierX = pad + fillW;

    // Soft under-glow
    ctx.save();
    const aura = ctx.createRadialGradient(frontierX, height / 2, 3, frontierX, height / 2, 105);
    aura.addColorStop(0, `${meta.glow}4d`);
    aura.addColorStop(1, 'transparent');
    ctx.fillStyle = aura;
    ctx.fillRect(0, 0, width, height);
    ctx.restore();

    // 3D Glass Tube Shell
    ctx.save();
    const shellGrad = ctx.createLinearGradient(0, cylY, 0, cylY + cylH);
    shellGrad.addColorStop(0, 'rgba(20, 27, 46, 0.94)');
    shellGrad.addColorStop(0.5, 'rgba(9, 12, 22, 0.98)');
    shellGrad.addColorStop(1, 'rgba(20, 27, 46, 0.94)');
    ctx.fillStyle = shellGrad;
    ctx.strokeStyle = 'rgba(255, 255, 255, 0.16)';
    ctx.lineWidth = 1.4;
    ctx.beginPath();
    ctx.roundRect(pad, cylY, trackW, cylH, radius);
    ctx.fill();
    ctx.stroke();

    ctx.beginPath();
    ctx.roundRect(pad + 2, cylY + 2, trackW - 4, cylH - 4, radius - 2);
    ctx.clip();

    // Nebula Glass Fill (Scheme A)
    const activeGrad = ctx.createLinearGradient(pad, 0, frontierX, 0);
    activeGrad.addColorStop(0, `${meta.fillA}aa`);
    activeGrad.addColorStop(0.65, `${meta.fillB}dd`);
    activeGrad.addColorStop(1, meta.glow);

    ctx.save();
    ctx.shadowColor = meta.glow;
    ctx.shadowBlur = 20;
    ctx.fillStyle = activeGrad;
    ctx.beginPath();
    ctx.roundRect(pad + 2, cylY + 3, fillW - 2, cylH - 6, radius - 3);
    ctx.fill();
    ctx.restore();

    // Vertical 3D cylindrical volume shading
    const volGrad = ctx.createLinearGradient(0, cylY + 3, 0, cylY + cylH - 3);
    volGrad.addColorStop(0, 'rgba(255, 255, 255, 0.30)');
    volGrad.addColorStop(0.3, 'rgba(255, 255, 255, 0.05)');
    volGrad.addColorStop(0.75, 'rgba(0, 0, 0, 0.24)');
    volGrad.addColorStop(1, 'rgba(255, 255, 255, 0.12)');
    ctx.fillStyle = volGrad;
    ctx.fillRect(pad + 2, cylY + 3, fillW - 2, cylH - 6);

    // Flush inner curved meniscus & inner translucent micro-grip (zero protruding handle)
    const rimGrad = ctx.createRadialGradient(frontierX - 6, height / 2, 2, frontierX - 6, height / 2, cylH * 0.65);
    rimGrad.addColorStop(0, 'rgba(255, 255, 255, 0.72)');
    rimGrad.addColorStop(0.28, `${meta.glow}99`);
    rimGrad.addColorStop(1, 'transparent');
    ctx.save();
    ctx.fillStyle = rimGrad;
    ctx.beginPath();
    ctx.roundRect(pad + 2, cylY + 3, fillW - 2, cylH - 6, radius - 3);
    ctx.fill();

    ctx.strokeStyle = 'rgba(255, 255, 255, 0.52)';
    ctx.lineWidth = 1.3;
    ctx.beginPath();
    const capR = Math.max(7, (cylH - 10) / 2);
    const capCx = Math.max(pad + 2 + capR, frontierX - capR - 1);
    ctx.arc(capCx, height / 2, capR, -Math.PI * 0.42, Math.PI * 0.42);
    ctx.stroke();

    const gripAlpha = isDragging ? 0.85 : (hoverRatio !== null ? 0.5 : 0.22);
    ctx.fillStyle = `rgba(255, 255, 255, ${gripAlpha})`;
    ctx.fillRect(Math.max(pad + 10, frontierX - 10), height / 2 - 6, 2.5, 12);
    ctx.restore();

    // Flowing starlight stream motes with subtle velocity trails
    for (const m of motes) {
      m.u += m.speed * (0.55 + activeIdx * 0.34 + Math.abs(velocity) * 14);
      if (m.u > 1) { m.u = 0; m.v = (Math.random() - 0.5) * (cylH - 15); }
      const mx = pad + 8 + m.u * Math.max(14, fillW - 16);
      const my = height / 2 + m.v + Math.sin(t * 2.5 + m.u * 8) * 1.6;
      if (mx <= frontierX - 5) {
        ctx.save();
        ctx.globalAlpha = m.alpha * 0.85;
        ctx.strokeStyle = 'rgba(255, 255, 255, 0.3)';
        ctx.lineWidth = Math.max(0.7, m.r * 0.78);
        ctx.beginPath();
        ctx.moveTo(Math.max(pad + 4, mx - m.tail * (0.7 + activeIdx * 0.14)), my);
        ctx.lineTo(mx, my);
        ctx.stroke();

        ctx.fillStyle = '#ffffff';
        ctx.shadowColor = meta.glow;
        ctx.shadowBlur = 7;
        ctx.beginPath();
        ctx.arc(mx, my, m.r, 0, Math.PI * 2);
        ctx.fill();
        ctx.restore();
      }
    }

    // Subtle etched ticks & top glass specular highlight
    for (let i = 1; i < REASONING_LEVEL_META.length - 1; i++) {
      const tx = pad + (trackW * i) / (REASONING_LEVEL_META.length - 1);
      ctx.strokeStyle = 'rgba(255, 255, 255, 0.08)';
      ctx.lineWidth = 1;
      ctx.beginPath();
      ctx.moveTo(tx, cylY + 10);
      ctx.lineTo(tx, cylY + cylH - 10);
      ctx.stroke();
    }
    const spec = ctx.createLinearGradient(0, cylY + 2, 0, cylY + 12);
    spec.addColorStop(0, 'rgba(255, 255, 255, 0.24)');
    spec.addColorStop(1, 'transparent');
    ctx.fillStyle = spec;
    ctx.fillRect(pad + 8, cylY + 2, trackW - 16, 10);

    ctx.restore(); // End clip

    // Sparks outside tube during drag or high overdrive
    if ((isDragging || activeIdx >= 5) && Math.random() < (isDragging ? 0.6 : 0.22)) {
      particles.push({
        x: frontierX - 3 + (Math.random() - 0.5) * 6,
        y: height / 2 + (Math.random() - 0.5) * 20,
        vx: (Math.random() - 0.5) * 1.3 - velocity * 18,
        vy: -0.5 - Math.random() * 1.2,
        color: Math.random() < 0.4 ? '#ffffff' : meta.glow,
        size: 0.85 + Math.random() * 1.2,
        life: 16 + Math.random() * 16,
        maxLife: 32
      });
    }
    for (let i = particles.length - 1; i >= 0; i--) {
      const p = particles[i];
      p.x += p.vx;
      p.y += p.vy;
      p.vy += 0.03;
      p.vx *= 0.98;
      p.life -= 1;
      if (p.life <= 0) {
        particles.splice(i, 1);
        continue;
      }
      const a = Math.max(0, p.life / p.maxLife);
      ctx.save();
      ctx.globalAlpha = a * 0.92;
      ctx.fillStyle = p.color;
      ctx.shadowColor = p.color;
      ctx.shadowBlur = 10;
      ctx.beginPath();
      ctx.arc(p.x, p.y, p.size * (0.65 + a * 0.4), 0, Math.PI * 2);
      ctx.fill();
      ctx.restore();
    }

    effortCylinderRafId = requestAnimationFrame(drawFrame);
  };

  effortCylinderRafId = requestAnimationFrame(drawFrame);
}

function showComposerPopover(pop, anchor) {
  pop.hidden = false;
  const rect = anchor.getBoundingClientRect();
  const { width, height } = pop.getBoundingClientRect();
  pop.style.left = Math.max(12, Math.min(window.innerWidth - 12, rect.right) - width) + 'px';
  pop.style.top = Math.max(12, rect.top - height - 10) + 'px';
}

function openEffortPopover(anchorBtn) {
  const pop = $('effortPopover');
  if (!pop || !anchorBtn) return;
  if (!pop.hidden && pop.dataset.anchorId === (anchorBtn.dataset.anchorKey || 'effort')) {
    closeEffortPopover();
    return;
  }
  closeRosterModelPopover();
  closePermPopover();
  const cur = normalizeEffortId(state.settings?.reasoningEffort);
  pop.dataset.anchorId = anchorBtn.dataset.anchorKey || 'effort';
  renderEffortPopoverContent(cur);
  showComposerPopover(pop, anchorBtn);

  mountEffortNebulaCylinder(cur);

  pop.onclick = (ev) => {
    const tick = ev.target.closest('[data-effort-pick]');
    if (tick) {
      ev.stopPropagation();
      const picked = tick.dataset.effortPick;
      pop._syncCylinder?.(picked);
      saveReasoningEffort(picked);
    }
  };
}

function closePermPopover() {
  const pop = $('permPopover');
  if (!pop) return;
  pop.hidden = true;
  pop.replaceChildren();
  delete pop.dataset.anchorId;
}

function permissionPolicyLabel(policy) {
  return policy === 'safe' ? '安全审批' : '完全访问';
}

function openPermPopover(anchorBtn, preferredScope = null) {
  const pop = $('permPopover');
  if (!pop || !anchorBtn) return;
  const anchorKey = anchorBtn.dataset.anchorKey || 'perm';
  if (!pop.hidden && !preferredScope && pop.dataset.anchorId === anchorKey) {
    closePermPopover();
    return;
  }
  closeEffortPopover();
  closeRosterModelPopover();
  closeWorkspacePopover();
  closeActiveCselect();

  const permState = workspace.getPermissionState();
  const hasRoom = !!permState.roomId;
  const activeScope = preferredScope && (preferredScope !== 'room' || hasRoom)
    ? preferredScope
    : (hasRoom ? 'room' : (permState.projectPermission ? 'project' : 'global'));

  const scopeTitles = { room: '当前对话', project: '当前项目', global: '全局设置' };
  const inheritedFromProject = permState.projectPermission || permState.globalPermission || 'auto';
  const currentValue = permState[`${activeScope}Permission`] || '';

  const iconLock = '<svg width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><rect x="3" y="11" width="18" height="11" rx="2"/><path d="M7 11V7a5 5 0 0 1 10 0v4"/></svg>';
  const iconAuto = '<svg width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M12 22s8-4 8-10V5l-8-3-8 3v7c0 6 8 10 8 10z"/><path d="M12 8v4"/><path d="M12 16h.01"/></svg>';
  const iconFollow = '<svg width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><polyline points="9 14 4 9 9 4"/><path d="M20 20v-7a4 4 0 0 0-4-4H4"/></svg>';

  const options = [];
  if (activeScope === 'room') {
    options.push({
      value: '',
      label: '跟随默认',
      badge: `${permState.projectPermission ? '项目' : '全局'} · ${permissionPolicyLabel(inheritedFromProject)}`,
      desc: '未单独覆盖时沿用项目或全局权限策略。',
      icon: iconFollow
    });
  } else if (activeScope === 'project') {
    options.push({
      value: '',
      label: '跟随全局',
      badge: `全局 · ${permissionPolicyLabel(permState.globalPermission)}`,
      desc: '此项目目录不单独锁定，随全局默认策略变化。',
      icon: iconFollow
    });
  }
  options.push({
    value: 'safe',
    label: '安全审批',
    badge: activeScope === 'global' ? '全局生效' : '',
    desc: '写文件与执行敏感命令前需经内联审批确认。',
    icon: iconLock
  });
  options.push({
    value: 'auto',
    label: '完全访问',
    badge: activeScope === 'global' ? '默认推荐' : '',
    desc: '允许智能体直接读写工作区并执行命令，协同全速运行。',
    icon: iconAuto
  });

  const scopeBtns = [
    ...(hasRoom ? [{ id: 'room', label: '会话' }] : []),
    { id: 'project', label: '项目' },
    { id: 'global', label: '全局' }
  ];

  pop.dataset.anchorId = anchorKey;
  pop.innerHTML =
    `<div class="perm-pop-head">` +
      `<span class="perm-pop-title">${escapeHtml(scopeTitles[activeScope])}</span>` +
      `<div class="perm-scope-tabs" role="tablist" aria-label="权限作用范围">` +
        scopeBtns.map((t) =>
          `<button class="perm-scope-tab ${t.id === activeScope ? 'active' : ''}" data-perm-scope="${escapeHtml(t.id)}" type="button" role="tab" aria-selected="${t.id === activeScope}">${escapeHtml(t.label)}</button>`
        ).join('') +
      `</div>` +
    `</div>` +
    `<div class="perm-opt-list">` +
      options.map((o) => {
        const isSel = currentValue === o.value;
        return `<button class="perm-opt-btn ${isSel ? 'selected' : ''}" data-perm-pick="${escapeHtml(o.value)}" type="button">` +
          `<span class="perm-opt-icon" aria-hidden="true">${o.icon}</span>` +
          `<div class="perm-opt-main">` +
            `<div class="perm-opt-top"><span class="perm-opt-label">${escapeHtml(o.label)}</span>${o.badge ? `<span class="perm-opt-badge">${escapeHtml(o.badge)}</span>` : ''}</div>` +
            `<div class="perm-opt-desc">${escapeHtml(o.desc)}</div>` +
          `</div>` +
          `<span class="perm-opt-check">${isSel ? '✓' : ''}</span>` +
        `</button>`;
      }).join('') +
    `</div>`;
  showComposerPopover(pop, anchorBtn);

  pop.onclick = async (ev) => {
    const scopeBtn = ev.target.closest('[data-perm-scope]');
    if (scopeBtn) {
      ev.stopPropagation();
      openPermPopover(anchorBtn, scopeBtn.dataset.permScope);
      return;
    }
    const pickBtn = ev.target.closest('[data-perm-pick]');
    if (pickBtn) {
      ev.stopPropagation();
      const val = pickBtn.dataset.permPick ?? '';
      try {
        await workspace.setPermission(activeScope, val);
        closePermPopover();
      } catch (err) {
        if (!err?.reported) showToast(err?.message || '权限更新失败', 'error');
      }
    }
  };
}

function updatePermissionPills() {
  const scope = workspace.scope();
  const isSafe = scope.policy === 'safe';
  const title = '点击切换权限策略（安全审批 / 完全访问）';
  const text = `${scope.name} · ${permissionPolicyLabel(scope.policy)}`;
  for (const btn of document.querySelectorAll('[data-toggle-perm]')) {
    btn.classList.toggle('safe', isSafe);
    if (btn.title !== title) btn.title = title;
    if (btn.textContent !== text) btn.textContent = text;
  }
}

function currentWorkspacePath() {
  if (state.draftRoom) return state.draftRoom.workspacePath || state.heroWorkspace || state.settings.defaultWorkspace;
  const c = state.detail?.conversation;
  if (c) return c.worktreePath || c.workspacePath || state.settings.defaultWorkspace;
  return state.heroWorkspace || state.settings.defaultWorkspace;
}

function updateWorkspaceBreadcrumb() {
  const ws = state.draftRoom?.workspacePath
    || state.detail?.conversation?.workspacePath
    || state.heroWorkspace
    || state.settings.defaultWorkspace;
  const locked = isCurrentRoomWorkspaceLocked();
  $('workspaceLabel').textContent = basename(ws);
  const btn = $('btnWorkspaceBreadcrumb');
  btn.classList.toggle('ws-locked', locked);
  btn.title = locked
    ? `工作目录: ${ws || ''}（对话已开始，已锁定）`
    : (ws ? `工作目录: ${ws}（点击切换）` : '点击选择项目工作目录');
}

// ---- Agents & Conversations ----

let agentListVersion = 0;
async function loadAgents(rediscover = false) {
  const version = ++agentListVersion;
  const agents = rediscover ? await postJson('/api/agents/discover') : await api('/api/agents');
  if (version !== agentListVersion) return;
  state.agents = agents;
  const ready = getExecutableAgents();
  $('onlineAgentsDot').textContent = String(ready.length);
  renderAgentSelects();
  if (!$('heroView').hidden) renderHeroState();
  else if (state.draftRoom) renderDraftRoom();
  else if (state.detail) {
    if (state.detail.conversation.kind === 'direct') syncDirectChatSelectors(state.detail.members[0]);
    else renderMembersPane();
  }
}

let conversationListVersion = 0;
async function loadConversations() {
  const version = ++conversationListVersion;
  const conversations = await api('/api/conversations');
  if (version !== conversationListVersion) return;
  state.conversations = conversations;
  renderConversationLists();
}

function renderAgentSelects() {
  const usable = getExecutableAgents();
  const opts = usable.map((a) => `<option value="${escapeHtml(a.id)}">${escapeHtml(a.name)} (@${escapeHtml(a.handle)})</option>`).join('');
  $('addMemberSelect').innerHTML = opts;
  $('delegateAgentSelect').innerHTML = opts;
  $('handoffAgentSelect').innerHTML = opts;
  $('arenaAgentA').innerHTML = opts;
  $('arenaAgentB').innerHTML = opts;
  if (usable.length > 1) $('arenaAgentB').selectedIndex = 1;
  syncArenaModelSelects();
  syncHeroDirectSelectors();
  for (const id of ['addMemberSelect', 'delegateAgentSelect', 'handoffAgentSelect', 'arenaAgentA', 'arenaAgentB']) {
    syncCustomSelect($(id));
  }
}

function compareAgentAuth(a, b) {
  const rank = (x) => (x.authStatus === 'logged_in' || x.authStatus === 'custom_api' ? 0 : 1);
  return rank(a) - rank(b);
}

function fillModelSelect(selectEl, agent, currentModel, emptyPrefix) {
  if (!selectEl) return;
  selectEl.innerHTML = buildAgentModelOptionsHtml(agent, currentModel, false, emptyPrefix).html;
  syncCustomSelect(selectEl);
}

function fillAgentSelectOptions(selectEl, agents, selectedId, renderOption) {
  selectEl.innerHTML = agents.length
    ? agents.map(renderOption).join('')
    : '<option value="">无可用智能体</option>';
  if (selectedId && agents.some((a) => a.id === selectedId)) selectEl.value = selectedId;
  syncCustomSelect(selectEl);
}

function syncHeroDirectSelectors() {
  const selA = $('heroDirectAgent');
  if (!selA) return;
  const usable = getExecutableAgents();
  const prev = workspace.homeAgent() || selA.value;
  const ordered = [...usable].sort(compareAgentAuth);
  fillAgentSelectOptions(selA, ordered, prev,
    (a) => `<option value="${escapeHtml(a.id)}">${escapeHtml(formatAgentOptionLabel(a))}</option>`);
  syncHeroDirectModelSelect();
}

function syncHeroDirectModelSelect() {
  const selA = $('heroDirectAgent');
  const selM = $('heroDirectModel');
  if (!selA || !selM) return;
  const agent = state.agents.find((a) => a.id === selA.value) || null;
  const preferred = workspace.project();
  const selected = preferred?.agentId === selA.value ? preferred.model : agent?.defaultModel;
  selM.innerHTML = buildAgentModelOptionsHtml(agent, selected || '', false, '默认模型').html;
  state.heroDirectEffort = getRememberedModelEffort(agent, selM.value || agent?.defaultModel || agent?.cliDefaultModel || '');
  syncCustomSelect(selM);
  renderAuthWarningStrip($('heroAuthWarn'), agent);
}

function syncDirectChatSelectors(member) {
  const selA = $('directChatAgentSelect');
  const selM = $('directChatModelSelect');
  const usable = getExecutableAgents();
  const currentAgentId = member?.agentId || usable[0]?.id || '';
  if (selA) {
    const ordered = [...usable].sort(compareAgentAuth);
    const hasCurrentInUsable = ordered.some((a) => a.id === currentAgentId);
    const currentFallback = (!hasCurrentInUsable && currentAgentId)
      ? state.agents.find((a) => a.id === currentAgentId)
      : null;
    const opts = currentFallback ? [currentFallback, ...ordered] : ordered;
    fillAgentSelectOptions(selA, opts, currentAgentId, (a) => {
      const suffix = isModelProvider(a) ? ' (仅作模型提供方，请改选本地 CLI)' : '';
      const dis = currentFallback && a.id === currentFallback.id ? ' disabled' : '';
      return `<option value="${escapeHtml(a.id)}"${dis}>${escapeHtml(formatAgentOptionLabel(a) + suffix)}</option>`;
    });
  }
  const ag = state.agents.find((a) => a.id === (selA?.value || currentAgentId)) || null;
  fillModelSelect(selM, ag, member?.modelOverride || '', '默认模型');
  renderAuthWarningStrip($('directAuthWarn'), ag);
}

function syncArenaModelSelects() {
  for (const suffix of ['A', 'B']) {
    const aSel = $(`arenaAgent${suffix}`);
    const mSel = $(`arenaModel${suffix}`);
    if (!aSel) continue;
    const agent = state.agents.find((a) => a.id === aSel.value);
    fillModelSelect(mSel, agent, agent?.defaultModel || '', '跟随智能体默认');
  }
}

const conversationWorkspace = item => (item.conversation?.workspacePath || '').trim().toLowerCase();
const conversationRunning = item => !!(item.conversation.id === state.activeId ? state.isRunning : item.running);
const conversationBadge = item => conversationRunning(item)
  ? '<span class="conv-running-tag">● 对话中</span>' : inbox.badge(item.conversation.id);
const runningDot = '<span class="ws-running-dot" title="此工作区内有对话正在执行"></span>';

function currentWorkspaceKey() {
  return (state.draftRoom?.workspacePath || state.detail?.conversation?.workspacePath ||
    state.heroWorkspace || state.settings.defaultWorkspace || '').trim().toLowerCase();
}

function updateSidebarActivity(id, selecting = false) {
  const item = state.conversations.find(entry => entry.conversation.id === id) || state.detail;
  if (!item || item.conversation.id !== id) return;
  if (id === state.activeId) item.running = state.isRunning;
  const tree = $('workspacesTree');
  const filter = $('inboxFilter')?.value;
  if (!tree.childElementCount || filter === 'running' || (selecting && filter === 'unread'))
    return renderConversationLists();
  const row = tree.querySelector(`[data-conv-id="${CSS.escape(id)}"]`);
  if (selecting) {
    const old = tree.querySelector('.conv-item.active');
    if (old && old !== row) {
      old.classList.remove('active');
      old.querySelector('.room-flags').outerHTML = inbox.actions(old.dataset.convId);
    }
    row?.classList.add('active');
    const current = currentWorkspaceKey();
    for (const folder of tree.querySelectorAll('[data-ws-group]'))
      folder.classList.toggle('is-current-ws', folder.dataset.wsGroup.toLowerCase() === current);
  }
  if (row) {
    row.firstElementChild.classList.toggle('is-active', item.running);
    row.querySelector('.conv-running-tag, .inbox-badge')?.remove();
    row.querySelector('.conv-item-title-row').insertAdjacentHTML('beforeend', conversationBadge(item));
  }
  const key = conversationWorkspace(item);
  const folder = row?.closest('[data-ws-group]') || [...tree.querySelectorAll('[data-ws-group]')]
    .find(el => el.dataset.wsGroup.toLowerCase() === key);
  if (!folder) return;
  const active = item.running || state.conversations.some(c => c.running && conversationWorkspace(c) === key);
  const dot = folder.querySelector('.ws-running-dot');
  if (!active) dot?.remove();
  else if (!dot) folder.querySelector('.ws-count-pill').insertAdjacentHTML('beforebegin', runningDot);
}

function renderConversationLists() {
  const teamListEl = $('teamQuickList');
  if (teamListEl) teamListEl.hidden = teamsCollapsed;
  const teamChev = $('teamsSectionChevron');
  if (teamChev) teamChev.textContent = teamsCollapsed ? '▸' : '▾';

  const treeEl = $('workspacesTree');
  if (!treeEl) return;

  const q = state.searchQuery.trim().toLowerCase();
  const inboxVal = $('inboxFilter')?.value || 'all';
  const categories = getNormalizedWorkspaceCategories();
  const knownWorkspaces = getKnownWorkspaces(categories);
  const childrenByWorkspace = new Map();
  for (const item of state.conversations || []) {
    const key = conversationWorkspace(item);
    if (!childrenByWorkspace.has(key)) childrenByWorkspace.set(key, []);
    childrenByWorkspace.get(key).push(item);
  }
  const activeWsKey = currentWorkspaceKey();

  const renderItem = (item) => {
    const { conversation: c, members } = item;
    const active = c.id === state.activeId ? 'active' : '';
    const isConvRunning = conversationRunning(item);
    const isGroup = c.kind === 'group';
    const lead = members[0];
    const avatarHtml = isGroup
      ? renderGroupClusterHtml(members, { active: isConvRunning })
      : renderCliAvatarHtml({
          agentId: lead?.agentId,
          handle: lead?.effectiveHandle || lead?.memberHandle || lead?.agentHandle,
          name: lead?.agentName || lead?.effectiveName,
          color: lead?.agentColor,
          size: 26,
          circle: true,
          active: isConvRunning
        });
    const runningBadge = conversationBadge(item);
    const subText = isGroup
      ? `${MODE_LABELS[c.groupMode] || c.groupMode} · ${members.length}人`
      : (lead?.effectiveName || lead?.agentName || '单聊');
    return `<div class="conv-item ${active}" data-conv-id="${escapeHtml(c.id)}">` +
      avatarHtml +
      `<div class="conv-item-main" role="button" tabindex="0" aria-label="${escapeHtml(c.title)}">` +
        `<div class="conv-item-title-row"><div class="conv-item-title">${escapeHtml(c.title)}</div>${runningBadge}</div>` +
        `<div class="conv-item-sub">${isGroup ? '<span class="conv-kind-badge">[群]</span>' : ''}<span>${escapeHtml(subText)}</span></div>` +
      `</div>` +
      `<div class="conv-item-actions">` + inbox.actions(c.id) + `<button class="conv-del" data-del-conv="${escapeHtml(c.id)}" title="删除会话" type="button">✕</button></div>` +
    `</div>`;
  };

  const convMatches = (item) => {
    if (!q) return true;
    const { conversation: c, members } = item;
    return c.title.toLowerCase().includes(q) ||
      (c.workspacePath || '').toLowerCase().includes(q) ||
      (c.branchName || '').toLowerCase().includes(q) ||
      members.some((m) =>
        (m.agentName || '').toLowerCase().includes(q) ||
        (m.effectiveName || '').toLowerCase().includes(q) ||
        (m.effectiveHandle || m.agentHandle || '').toLowerCase().includes(q)
      );
  };

  const buildWorkspaceFolderHtml = (ws, catId) => {
    const key = ws.toLowerCase();
    const wsName = basename(ws) || ws;
    const wsMatched = !q || wsName.toLowerCase().includes(q) || key.includes(q);
    const allChildren = childrenByWorkspace.get(key) || [];
    const shownChildren = inbox.filter(wsMatched ? allChildren : allChildren.filter(convMatches));
    if (!shownChildren.length && inboxVal !== 'all') return null;
    if (q && !wsMatched && shownChildren.length === 0) return null;

    const isCollapsed = !q && collapsedWorkspaces.has(key);
    const isCurrentWs = activeWsKey && key === activeWsKey;
    const hasRunning = allChildren.some(conversationRunning);
    const canRemove = allChildren.length === 0;

    return `<div class="ws-folder-group ${isCollapsed ? 'collapsed' : ''} ${isCurrentWs ? 'is-current-ws' : ''}" data-ws-group="${escapeHtml(ws)}" data-ws-cat-id="${escapeHtml(catId)}">` +
      `<div class="ws-folder-head" draggable="true" data-toggle-ws="${escapeHtml(ws)}" title="${escapeHtml(ws)}（按住可拖动排序或跨分类移动）">` +
        `<div class="ws-folder-title-wrap">` +
          `<span class="ws-chevron">▾</span>` +
          `<svg class="ws-folder-ico" width="13" height="13" viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.45"><path d="M2 4.5A1.5 1.5 0 0 1 3.5 3h2.6l1.3 1.5H12.5A1.5 1.5 0 0 1 14 6v5.5a1.5 1.5 0 0 1-1.5 1.5h-9A1.5 1.5 0 0 1 2 11.5v-7z"/></svg>` +
          `<span class="ws-folder-name">${escapeHtml(wsName)}</span>` +
          (hasRunning ? runningDot : '') +
          `<span class="ws-count-pill">${allChildren.length}</span>` +
        `</div>` +
        `<div class="ws-folder-actions">` +
          `<button class="ws-act-btn" data-ws-new-direct="${escapeHtml(ws)}" title="在此工作区新建单聊" type="button">+单聊</button>` +
          `<button class="ws-act-btn" data-ws-new-group="${escapeHtml(ws)}" title="在此工作区新建群聊" type="button">+群聊</button>` +
          (canRemove ? `<button class="ws-act-btn del" data-ws-remove="${escapeHtml(ws)}" title="从工作区列表移除" type="button">✕</button>` : '') +
        `</div>` +
      `</div>` +
      `<div class="ws-folder-children">` +
        (shownChildren.length === 0
          ? `<div class="ws-empty-hint"><span>暂无会话</span><button class="ws-act-btn" data-ws-new-direct="${escapeHtml(ws)}" type="button">+ 发起对话</button></div>`
          : shownChildren.map(renderItem).join('')) +
      `</div>` +
    `</div>`;
  };

  const isFiltered = !!q || inboxVal !== 'all';
  const createRowHtml = creatingWsCategory
    ? `<div id="wsCatCreateRow" class="ws-cat-create-row">` +
        `<input id="wsCatCreateInput" class="input-compact" type="text" maxlength="30" placeholder="分类名称" />` +
        `<button id="btnConfirmWsCatCreate" class="btn btn-primary btn-xs" type="button">确定</button>` +
        `<button id="btnCancelWsCatCreate" class="btn btn-ghost btn-xs" type="button">取消</button>` +
      `</div>`
    : '';

  const visibleCats = categories.map((cat) => {
    const folderHtmlList = cat.workspacePaths.map((ws) => buildWorkspaceFolderHtml(ws, cat.id)).filter(Boolean);
    if (isFiltered && folderHtmlList.length === 0) return null;
    const isCatCollapsed = !q && !!cat.collapsed;
    const actionsHtml = cat.isDefault
      ? ''
      : `<div class="ws-cat-actions">` +
          `<button class="ws-act-btn" data-ws-cat-rename="${escapeHtml(cat.id)}" title="重命名分类" type="button">✎</button>` +
          `<button class="ws-act-btn del" data-ws-cat-del="${escapeHtml(cat.id)}" title="删除分类（工作区移回「项目」）" type="button">✕</button>` +
        `</div>`;
    return `<div class="ws-cat-group ${isCatCollapsed ? 'collapsed' : ''} ${cat.isDefault ? 'is-default-cat' : ''}" data-ws-cat-id="${escapeHtml(cat.id)}">` +
      `<div class="ws-cat-head" draggable="true" data-ws-cat-toggle="${escapeHtml(cat.id)}" data-ws-cat-drag="${escapeHtml(cat.id)}" title="${escapeHtml(cat.isDefault ? '内置分类（不可删除，可拖动调整位置）' : '点击折叠，拖动调整分类顺序')}">` +
        `<div class="ws-cat-title-wrap">` +
          `<span class="ws-cat-name">${escapeHtml(cat.name)}</span>` +
          `<span class="ws-cat-chevron">▾</span>` +
          `<span class="ws-count-pill">${cat.workspacePaths.length}</span>` +
        `</div>` +
        actionsHtml +
      `</div>` +
      `<div class="ws-cat-body" data-ws-cat-drop="${escapeHtml(cat.id)}">` +
        (folderHtmlList.length > 0
          ? folderHtmlList.join('')
          : `<div class="ws-cat-empty">将工作区拖到此处归类</div>`) +
      `</div>` +
    `</div>`;
  }).filter(Boolean);

  if ($('sidebarWsCount')) $('sidebarWsCount').textContent = String(knownWorkspaces.length);
  const toggleAllBtn = $('btnToggleAllWorkspaces');
  if (toggleAllBtn) {
    const allCollapsed = (knownWorkspaces.length > 0 || categories.length > 0) &&
      categories.every((c) => !!c.collapsed) &&
      knownWorkspaces.every((w) => collapsedWorkspaces.has(w.toLowerCase()));
    toggleAllBtn.textContent = allCollapsed ? '展开全部' : '折叠全部';
  }
  const hasCustomCat = categories.some((c) => !c.isDefault);
  const showEmptyNotice = !creatingWsCategory && (isFiltered ? visibleCats.length === 0 : (knownWorkspaces.length === 0 && !hasCustomCat));
  $('convEmptyNotice').hidden = !showEmptyNotice;
  $('convEmptyNotice').textContent = q ? '没有匹配的工作区或会话' : '点击上方「+ 添加工作区」添加项目目录';
  treeEl.innerHTML = createRowHtml + visibleCats.join('');
  if (creatingWsCategory) {
    const inp = $('wsCatCreateInput');
    if (inp && document.activeElement !== inp) {
      inp.focus();
    }
  }
}

// ---- Navigation & Selection ----

function pushHistory(id) {
  if (!id || state.history[state.historyIdx] === id) return;
  state.history = state.history.slice(0, state.historyIdx + 1);
  state.history.push(id);
  state.historyIdx = state.history.length - 1;
  updateHistoryButtons();
}

function updateHistoryButtons() {
  $('btnNavBack').disabled = state.historyIdx <= 0;
  $('btnNavForward').disabled = state.historyIdx < 0 || state.historyIdx >= state.history.length - 1;
}

let selectionVersion = 0;
let loadingConversation = null;
let viewedWrite = Promise.resolve();
let composerKey = 'home';
const drafts = new Map();
const COMPOSER_SESSION_KEY = 'choruscode:composer-drafts:v1';
let restoredComposerKey = null;
let restoringComposerSession = false;

function normalizeSessionDraft(raw) {
  if (!raw || typeof raw !== 'object') return null;
  const attachments = (Array.isArray(raw.attachments) ? raw.attachments : []).filter((a) =>
    a && typeof a === 'object' && ['image', 'file'].includes(a.kind) &&
    ['id', 'fileName', 'localPath', 'url'].every((key) => typeof a[key] === 'string')
  ).map((a) => ({ id: a.id, fileName: a.fileName, localPath: a.localPath, url: a.url, kind: a.kind }));
  return {
    text: typeof raw.text === 'string' ? raw.text : '',
    files: (Array.isArray(raw.files) ? raw.files : []).filter((f) => typeof f === 'string'),
    attachments
  };
}

// Each keystroke writes one draft. Transient upload and send state belong to this page only.
const draftStorageKey = key => COMPOSER_SESSION_KEY + ':' + key;
let storedComposerKey;
let migrateDrafts = false;

function loadDraft(key) {
  if (!drafts.has(key) && !migrateDrafts) {
    try {
      const draft = normalizeSessionDraft(JSON.parse(sessionStorage.getItem(draftStorageKey(key))));
      if (draft) drafts.set(key, draft);
    } catch {}
  }
  return drafts.get(key);
}

function storeDraft(key, draft) {
  if (draft && (draft.text || draft.files.length || draft.attachments.length)) {
    const { text, files, attachments } = draft;
    sessionStorage.setItem(draftStorageKey(key), JSON.stringify({ text, files, attachments }));
  } else {
    sessionStorage.removeItem(draftStorageKey(key));
  }
}

function forgetDraft(key) {
  drafts.delete(key);
  try { storeDraft(key, null); } catch {}
}

function saveInactiveDraft(key, draft) {
  if (drafts.get(key) !== draft) return;
  try { storeDraft(key, draft); } catch {}
}

function persistComposerSession() {
  if (restoringComposerSession) return;
  const current = composerDraft();
  current.text = composerInput().value;
  try {
    if (migrateDrafts) {
      // Replace the legacy document only after every individual draft was stored successfully.
      for (const [key, draft] of drafts) storeDraft(key, draft);
    } else {
      storeDraft(composerKey, current);
    }
    if (storedComposerKey !== composerKey || migrateDrafts) {
      sessionStorage.setItem(COMPOSER_SESSION_KEY, JSON.stringify({ version: 2, composerKey }));
      storedComposerKey = composerKey;
      migrateDrafts = false;
    }
  } catch {}
}

function restoreComposerSession() {
  restoringComposerSession = true;
  try {
    const saved = JSON.parse(sessionStorage.getItem(COMPOSER_SESSION_KEY));
    if (saved?.version === 1 && saved.drafts) {
      migrateDrafts = true;
      for (const [key, raw] of Object.entries(saved.drafts)) {
        const draft = normalizeSessionDraft(raw);
        if (draft) drafts.set(key, draft);
      }
    } else if (saved?.version === 2) storedComposerKey = saved.composerKey;
    else return;
    if (typeof saved.composerKey === 'string') restoredComposerKey = saved.composerKey;
    const home = loadDraft('home');
    if (home) {
      state.pendingFiles = home.files;
      state.pendingAttachments = home.attachments;
      $('heroInput').value = home.text;
      renderAttachmentStrips();
    }
  } catch {} finally { restoringComposerSession = false; }
}

function composerInput() { return $(composerKey === 'home' || composerKey.startsWith('home:') ? 'heroInput' : 'composerInput'); }
function homeComposerKey() { return `home:${workspace.projectKey(state.heroWorkspace || state.settings.defaultWorkspace)}`; }
function composerDraft() {
  if (!drafts.has(composerKey)) drafts.set(composerKey, { text: '', files: state.pendingFiles, attachments: state.pendingAttachments });
  return drafts.get(composerKey);
}
function switchComposer(key) {
  if (key === composerKey) return;
  closeComposerPopup($('heroMentionPopup'), state.mentionHero);
  closeComposerPopup($('mentionPopup'), state.mentionDock);
  persistComposerSession();
  composerKey = key;
  const next = loadDraft(key) || { text: '', files: [], attachments: [] };
  drafts.set(key, next);
  composerInput().value = next.text;
  state.pendingFiles = next.files;
  state.pendingAttachments = next.attachments;
  renderAttachmentStrips();
}
function clearConversationView() {
  upcomingReplies.disconnect();
  thinkingTrace.clear();
  liveMsgPhases.clear();
  $('timeline').replaceChildren();
  delete $('timeline').dataset.conversationId;
  $('conversationUsageDetails').open = false;
  clearTimeout(composerUsageRefreshTimer);
  composerUsageRequestVersion++;
  composerUsageState = { conversationId: '', data: null, pending: false, loaded: false, failed: false };
  composerRunStartedAt = 0;
}
function leaveSelection(key, deletedRoom) {
  if (deletedRoom !== state.activeId) inbox.remember();
  clearConversationView();
  pageVersion++;
  selectionVersion++;
  loadingConversation?.abort();
  loadingConversation = null;
  switchComposer(key);
  state.eventSource?.close();
  state.eventSource = null;
  state.activeId = null;
  state.detail = null;
  review.selectRoom();
  state.isRunning = false;
}
async function selectConversation(id, recordHistory = true, createdDetail = null) {
  loadingConversation?.abort();
  const request = loadingConversation = new AbortController();
  let detail = createdDetail;
  try {
    detail ??= await api(`/api/conversations/${id}`, { signal: request.signal });
  } catch (error) {
    if (request.signal.aborted || error.reported) return false;
    throw error;
  } finally {
    if (loadingConversation === request) loadingConversation = null;
  }
  if (request.signal.aborted || detail?.conversation?.id !== id) return false;
  // Keep the original room's stream and page requests alive until the new selection commits.
  selectionVersion++;
  pageVersion++;
  inbox.remember();
  if (state.activeId !== id) clearConversationView();
  closeWorkspacePopover();
  closeRosterModelPopover();
  switchComposer(id);
  state.draftRoom = null;
  state.activeId = id;
  renderTerminalSession();
  state.detail = detail;
  review.selectRoom();
  state.isRunning = detail.running;
  inbox.view(id);
  workspace.restore(id);
  if (recordHistory) pushHistory(id);
  updateSidebarActivity(id, true);
  renderActiveConversation();
  connectSse(id);
  viewedWrite = viewedWrite.catch(() => {}).then(() => postJson(`/api/conversations/${id}/viewed`));
  const shell = $('appShell');
  if (!shell.classList.contains('drawer-collapsed') && getActiveWorkbenchKind() === 'git') {
    loadGitDiff();
  }
  return true;
}

const roomWrites = new Map();

// Member edits return the full list and room edits return the full conversation.
async function writeRoomPart(part, path, changes, method = 'PATCH') {
  const options = { method, body: JSON.stringify(changes) };
  const id = state.activeId;
  if (!id) return false;
  const key = id + '/' + part;
  const selection = selectionVersion;
  let original;
  const write = () => {
    original = state.detail?.[part];
    return api(`/api/conversations/${id}${path}`, options);
  };
  const previous = roomWrites.get(key);
  const request = previous ? previous.catch(() => {}).then(write) : write();
  roomWrites.set(key, request);
  try {
    const result = await request;
    if (roomWrites.get(key) !== request || state.activeId !== id || !state.detail) return false;
    // A newer SSE edit or a reopened room may already supersede the response.
    if (selection !== selectionVersion || (original !== state.detail[part] && !sameSnapshot(state.detail[part], result))) {
      await refreshActiveConversation();
      return false;
    }
    roomRevision++;
    state.detail[part] = result;
    return true;
  } catch (error) {
    if (!error.reported) showToast(error.message, 'error');
    if (roomWrites.get(key) === request && state.activeId === id) await refreshActiveConversation();
    return false;
  } finally {
    if (roomWrites.get(key) === request) roomWrites.delete(key);
  }
}

let roomRevision = 0;
async function refreshActiveConversation() {
  const id = state.activeId;
  const selection = selectionVersion;
  const revision = ++roomRevision;
  const detail = await api(`/api/conversations/${id}`);
  if (state.activeId !== id || selection !== selectionVersion) return;
  // A GET can race the live stream. Rejoin for an ordered snapshot instead of losing deltas.
  if (revision !== roomRevision) return connectSse(id);
  applyRoomSnapshot(detail);
}

function clearActiveConversation(deletedRoom) {
  leaveSelection(homeComposerKey(), deletedRoom);
  closeWorkspacePopover();
  closeRosterModelPopover();
  state.draftRoom = null;
  renderTerminalSession();
  renderComposerMetrics();
  renderConversationLists();
  renderHeroState();
}

function harnessModelRoute(raw) {
  if (!raw.startsWith('[')) return null;
  try {
    const parts = JSON.parse(raw);
    if (Array.isArray(parts) && parts.length === 2 && parts.every((part) => typeof part === 'string' && part)) return parts;
  } catch {}
  return null;
}

function modelDisplayName(modelId, agent) {
  const raw = String(modelId || '').trim();
  const pr = parseProviderModelRoute(raw);
  if (pr) {
    const prov = state.agents.find((a) => a.id === pr.providerId);
    return prov ? `${pr.modelId} · ${prov.name}` : pr.modelId;
  }
  const entry = agent?.availableModels?.find((m) => m.id === raw);
  if (entry?.label) return entry.label;
  const route = harnessModelRoute(raw);
  return route ? `${route[1]} · ${route[0]}` : raw;
}

function shortModelLabel(modelId) {
  const raw = String(modelId || '').trim();
  if (!raw) return '';
  const pr = parseProviderModelRoute(raw);
  const model = pr ? pr.modelId : (harnessModelRoute(raw)?.[1] ?? raw);
  const clean = model.includes('/') ? model.split('/').pop() : model;
  return clean.length > 22 ? `${clean.slice(0, 21)}…` : clean;
}

let drawerGroupKey = null;

function updateContextControls(uiMode) {
  const isHome = uiMode === 'home';
  const isGroup = uiMode === 'group' || uiMode === 'draft-group';
  const isDraft = uiMode === 'draft-group' || uiMode === 'draft-direct';
  const isDirect = uiMode === 'direct' || uiMode === 'draft-direct';
  const enteringGroup = isGroup && drawerGroupKey !== composerKey;
  updatePermissionPills();
  drawerGroupKey = isGroup ? composerKey : null;

  $('headerConvControls').hidden = isHome;
  $('maxHopsSelect').hidden = !isGroup;
  $('btnSummaryModal').hidden = !isGroup || isDraft;
  $('btnExportMd').hidden = isHome || isDraft;
  $('btnHandoff').hidden = isHome || isDraft;

  $('btnComposerAgents').hidden = !isGroup;
  $('groupRoomBanner').hidden = !isGroup;
  $('timelineWrap').classList.toggle('is-group-chat', isGroup);
  if ($('directChatAgentSelect')) {
    $('directChatAgentSelect').hidden = !isDirect;
    syncCustomSelect($('directChatAgentSelect'));
  }
  $('directChatModelSelect').hidden = !isDirect;
  syncCustomSelect($('directChatModelSelect'));
  if (!isDirect && $('directAuthWarn')) {
    $('directAuthWarn').hidden = true;
  }

  const shell = $('appShell');
  if (!isGroup) {
    const hadMembers = workbench.tabs.some((t) => t.kind === 'members');
    if (hadMembers) {
      workbench.tabs = workbench.tabs.filter((t) => t.kind !== 'members');
      if (workbench.activeTabId === 'tool:members') {
        workbench.activeTabId = workbench.tabs[0]?.id || null;
      }
    }
    const kind = getActiveWorkbenchKind();
    if (workbench.tabs.length === 0 || (isHome && kind === 'tasks')) {
      shell.classList.add('drawer-collapsed');
      syncDrawerButtons(null);
      renderWorkbenchTabs();
    } else if (workbench.activeTabId) {
      activateWorkbenchTab(workbench.activeTabId, { ensureOpen: !shell.classList.contains('drawer-collapsed') });
    }
  } else if (enteringGroup) {
    shell.classList.add('drawer-collapsed');
    $('groupBannerRoster').hidden = false;
    syncDrawerButtons(null);
    renderWorkbenchTabs();
  } else {
    renderWorkbenchTabs();
  }
}

function renderHeroState() {
  if (state.draftRoom) {
    renderDraftRoom();
    return;
  }
  if (!state.activeId) {
    const key = homeComposerKey();
    if (composerKey === 'home' && drafts.has('home') && !loadDraft(key)) {
      drafts.set(key, drafts.get('home'));
      forgetDraft('home');
      composerKey = key;
      persistComposerSession();
    }
    switchComposer(key);
  }
  dispatchHub?.hide();

  const readyAgents = getExecutableAgents();
  $('heroView').hidden = false;
  $('timelineWrap').hidden = true;
  if ($('btnScrollBottom')) $('btnScrollBottom').hidden = true;
  updateContextControls('home');

  $('convTitle').textContent = '新建单聊 / 选择团队';
  $('convTitle').classList.remove('editable');
  $('convBranchPill').hidden = true;
  $('heroTitle').textContent = '今天要聊点什么？';
  $('heroSub').hidden = true;

  const heroWs = state.heroWorkspace || state.settings.defaultWorkspace;
  if ($('heroWsLabel')) $('heroWsLabel').textContent = basename(heroWs);
  if ($('btnHeroWtToggle')) {
    $('btnHeroWtToggle').classList.toggle('active', !!state.heroUseWorktree);
    $('btnHeroWtToggle').textContent = state.heroUseWorktree ? '🌿 Worktree 隔离' : '💻 本地目录';
  }

  syncHeroDirectSelectors();

  const teamsBar = $('heroTeamsBar');
  if (teamsBar) {
    teamsBar.hidden = false;
    teamsBar.innerHTML =
      `<span style="font-size:11.5px;color:var(--text-muted);">快速进入团队群聊:</span>` +
      state.presets.map((t) => {
        const iconsHtml = renderTeamIcons(t);
        return `<button class="team-select-pill" data-hero-team="${escapeHtml(t.id)}" title="${escapeHtml(t.description || t.name)}" type="button">` +
          `${iconsHtml}${escapeHtml(t.name)} <span style="opacity:0.7">(${(t.roles || []).length})</span></button>`;
      }).join('') +
      `<button class="team-select-pill" data-open-teams-from-hero="1" type="button">+ 管理团队</button>`;
  }

  const relayAgents = getEnabledModelProviders();
  const relayCount = relayAgents.length;
  const pendingCount = readyAgents.filter(a => a.authStatus === 'logged_out').length;
  $('heroReadyStatus').title = heroWs;
  $('heroReadyStatus').textContent = state.discoveryPending?.length ? '正在探测 ' + state.discoveryPending.join('、') : (readyAgents.length > 0 || relayCount > 0)
    ? `${basename(heroWs)} · 本地 CLI ${readyAgents.length} · 模型提供方 ${relayCount}` + (pendingCount ? ` · 待配置 ${pendingCount}` : '') + workspace.relaySummary(relayAgents)
    : '暂无可用智能体，请在设置中添加';
  workspace.restore('home');

  renderAttachmentStrips();
  renderQueuedMessages();
  updateWorkspaceBreadcrumb();
}

function draftAgentFields(agent, agentId = agent.id) {
  return {
    agentId,
    agentName: agent?.name || agentId,
    agentHandle: agent?.handle || agentId,
    agentColor: agent?.color || '#6366F1',
    agentDefaultModel: agent?.defaultModel || '',
    agentCliDefaultModel: agent?.cliDefaultModel || '',
    agentAuthStatus: agent?.authStatus || 'unknown'
  };
}

function draftMember(agent, idx, role = {}, handles = null) {
  const identity = draftAgentFields(agent, role.agentId || agent.id);
  const handle = handles ? resolveUniqueHandle(handles, role.handle, identity.agentHandle) : identity.agentHandle;
  return {
    ...identity,
    id: `draft_${idx}`,
    roleKey: role.roleKey || '',
    displayName: role.roleTitle || '',
    memberHandle: handle,
    effectiveName: role.roleTitle || identity.agentName,
    effectiveHandle: handle,
    rolePrompt: role.rolePrompt || '',
    isModerator: !!role.isModerator,
    modelOverride: role.modelOverride || '',
    reasoningEffortOverride: role.reasoningEffortOverride || ''
  };
}

function draftRoles(roles, usable) {
  const handles = new Set();
  return roles.map((role, idx) => {
    const agent = role.agentId ? state.agents.find(a => a.id === role.agentId) : usable[idx % usable.length];
    const roleKey = role.roleKey || resolveBuiltInRole(role)?.key || '';
    return draftMember(agent, idx, { ...role, roleKey }, handles);
  });
}

function startDraft(options) {
  closeWorkspacePopover();
  closeRosterModelPopover();
  if (options.kind === 'group') state.userCollapsedDrawerInGroup = false;
  leaveSelection(crypto.randomUUID());
  state.draftRoom = {
    teamId: null, teamName: '', customized: false, titleCustomized: false, description: '',
    groupMode: 'mention', maxAutoHops: 1, ...options
  };
  renderConversationLists();
  renderDraftRoom();
}

function openDirectDraftRoom(preferredAgentId = null, preferredWorkspace = null) {
  const usable = requireExecutableAgents();
  if (!usable) return;
  const ordered = [...usable].sort((a, b) => {
    const rank = (x) => (x.authStatus === 'logged_in' || x.authStatus === 'custom_api' ? 0 : 1);
    return rank(a) - rank(b);
  });
  const ws = String(preferredWorkspace || '').trim() || state.heroWorkspace || state.settings.defaultWorkspace;
  const prefs = workspace.project(ws);
  const pickId = preferredAgentId || prefs?.agentId || $('heroDirectAgent')?.value || ordered[0].id;
  const ag = usable.find((a) => a.id === pickId) || ordered[0];
  const heroModel = (!preferredAgentId && prefs?.agentId === ag.id) ? prefs.model : (!preferredAgentId && $('heroDirectAgent')?.value === ag.id)
    ? ($('heroDirectModel')?.value || '')
    : (ag.defaultModel || '');

  if (ws) collapsedWorkspaces.delete(ws.toLowerCase());
  const effort = !preferredAgentId && $('heroDirectAgent')?.value === ag.id ? state.heroDirectEffort : '';
  startDraft({
    kind: 'direct',
    title: `${ag.name} 单聊`,
    workspacePath: ws,
    useWorktree: !!(state.heroUseWorktree ?? state.settings.defaultUseWorktree),
    members: [draftMember(ag, 0, { modelOverride: heroModel, reasoningEffortOverride: effort })]
  });
}

let activeRosterPopState = null;

function closeRosterModelPopover() {
  const pop = $('rosterModelPopover');
  if (pop) {
    pop.hidden = true;
    pop.classList.remove('is-cascading');
  }
  activeRosterPopState = null;
  document.querySelectorAll('#groupBannerRoster .group-roster-pill.open').forEach((el) => el.classList.remove('open'));
}

function buildCascadingModelGroups(agent, currentModelId) {
  const defHint = agent?.defaultModel || agent?.cliDefaultModel || '';
  const groups = [];
  const byBase = new Map();
  const isAgy = isAntigravityAgent(agent);
  const pushOpt = (id, label, providerName = '') => {
    const clean = String(id || '').trim();
    if (!clean) return;
    const isBorrowed = !!parseProviderModelRoute(clean);
    const { base, tag } = isAgy && !isBorrowed ? splitModelEffortSuffix(clean) : { base: clean, tag: null };
    const key = base.toLowerCase();
    let grp = byBase.get(key);
    if (!grp) {
      const cap = getAgentSupportedEfforts(agent, clean);
      const baseEfforts = cap.mode === 'none' ? [] : cap.levels;
      grp = {
        key,
        id: base,
        label: tag ? base : (label || clean),
        providerName: providerName || '',
        efforts: tag ? [] : REASONING_ORDER.filter((x) => baseEfforts.includes(x)),
        variants: {},
        defaultTargetId: clean,
        defaultVariantTag: tag || ''
      };
      byBase.set(key, grp);
      groups.push(grp);
    }
    if (tag) {
      grp.variants[tag] = clean;
      if (!grp.efforts.includes(tag)) {
        grp.efforts = REASONING_ORDER.filter((x) => x === tag || grp.efforts.includes(x));
      }
    }
  };
  const pushDisplayModel = (modelId, includeProvider = true) => {
    const clean = String(modelId || '').trim();
    if (!clean) return;
    const pr = includeProvider ? parseProviderModelRoute(clean) : null;
    const prov = pr ? state.agents.find((a) => a.id === pr.providerId) : null;
    pushOpt(clean, modelDisplayName(clean, agent), prov?.name || '');
  };
  pushDisplayModel(currentModelId);
  pushDisplayModel(agent?.defaultModel);
  pushDisplayModel(agent?.cliDefaultModel, false);
  if (Array.isArray(agent?.availableModels)) {
    for (const m of agent.availableModels) {
      if (typeof m === 'string') pushOpt(m, m);
      else if (m && (m.id || m.name)) pushOpt(m.id || m.name, m.label || m.displayName || m.name || m.id);
    }
  }
  if (agent && !isModelProvider(agent)) {
    for (const p of getCompatibleProvidersForAgent(agent)) {
      for (const m of getProviderModelIds(p)) {
        pushOpt(encodeProviderModelRoute(p.id, m.id), `${m.label || m.id} · ${p.name}`, p.name);
      }
    }
  }

  return { defHint, groups };
}

const MODEL_CHECK_HTML = '<span class="model-opt-check">✓</span>';

function effortOptionHtml(label, modelId, effortId, selected) {
  return `<button type="button" class="model-effort-opt${selected ? ' selected' : ''}" ` +
    `data-pick-model="${escapeHtml(modelId)}" data-pick-effort="${escapeHtml(effortId)}">` +
    `<span>${escapeHtml(label)}</span>${selected ? MODEL_CHECK_HTML : ''}</button>`;
}

function effortSubmenuHtml(title, optionsHtml, foot) {
  return `<div class="model-effort-subhead">${escapeHtml(title)}</div>` +
    `<div class="model-effort-sublist">${optionsHtml}</div>` +
    `<div class="model-effort-subfoot">${escapeHtml(foot)}</div>`;
}

function cascadeModelButtonHtml(key, label, meta, selected, hovered, hasSubmenu) {
  const right = `${selected ? MODEL_CHECK_HTML : ''}${hasSubmenu ? '<span class="model-opt-chev">›</span>' : ''}`;
  return `<button class="model-opt-btn${selected ? ' selected' : ''}${hovered ? ' hovered' : ''}" ` +
    `data-cascade-model="${escapeHtml(key)}" type="button">` +
    `<div class="model-opt-main">` +
    `<div class="model-opt-name-row"><span class="model-opt-name">${escapeHtml(label)}</span></div>` +
    (meta ? `<div class="model-opt-meta">${escapeHtml(meta)}</div>` : '') +
    `</div>` +
    `<span class="model-opt-right">${right}</span>` +
    `</button>`;
}

function openSelectCascadingModelPicker(selectEl, triggerEl) {
  closeActiveCselect();
  const isHero = selectEl.id === 'heroDirectModel';
  const agentId = isHero
    ? ($('heroDirectAgent')?.value || '')
    : ($('directChatAgentSelect')?.value || state.detail?.members?.[0]?.agentId || state.draftRoom?.members?.[0]?.agentId || '');
  const agent = state.agents.find((a) => a.id === agentId);
  if (!agent) return;

  const member = !isHero ? (state.draftRoom?.members?.[0] || state.detail?.members?.[0] || null) : null;
  const currentModel = (!isHero && member?.modelOverride) || selectEl.value || '';
  const currentEffort = (isHero ? state.heroDirectEffort : member?.reasoningEffortOverride) || '';

  openCascadingModelPicker({
    anchorEl: triggerEl,
    scope: isHero ? 'hero' : 'direct',
    selectEl,
    agent,
    member,
    title: agent.name,
    subtitle: isHero ? '新建单聊 · 选模型与默认思考强度' : '当前单聊 · 切换模型与默认思考强度',
    currentModel,
    currentEffort
  });
}

function openRosterModelPopover(pillEl, member, idx, isDraft) {
  const pop = $('rosterModelPopover');
  if (!pop || !pillEl || !member) return;
  if (!pop.hidden && activeRosterPopState && activeRosterPopState.scope === 'roster' && activeRosterPopState.idx === idx && activeRosterPopState.isDraft === isDraft) {
    closeRosterModelPopover();
    return;
  }
  const agent = state.agents.find((a) => a.id === member.agentId);
  const effHandle = memberHandle(member);
  const effName = memberName(member);

  openCascadingModelPicker({
    anchorEl: pillEl,
    scope: 'roster',
    agent,
    member,
    idx,
    isDraft,
    title: `${effName} · @${effHandle}`,
    subtitle: `${agent?.name || member.agentName || ''} · 选模型与默认思考强度`,
    currentModel: member.modelOverride || '',
    currentEffort: member.reasoningEffortOverride || ''
  });
}

function openCascadingModelPicker(cfg) {
  const pop = $('rosterModelPopover');
  if (!pop || !cfg?.anchorEl) return;
  const { anchorEl, scope, agent, member, idx, isDraft, selectEl, title, subtitle, currentModel, currentEffort } = cfg;

  if (!pop.hidden && activeRosterPopState && activeRosterPopState.anchorEl === anchorEl) {
    closeRosterModelPopover();
    return;
  }
  closeWorkspacePopover();
  closeActiveCselect();
  closeEffortPopover();
  closePermPopover();

  const { defHint, groups } = buildCascadingModelGroups(agent, currentModel);
  const isAgy = isAntigravityAgent(agent);
  const groupKeyOf = (mid) => {
    const clean = String(mid || '').trim();
    if (!clean) return '';
    if (parseProviderModelRoute(clean)) return clean.toLowerCase();
    return (isAgy ? splitModelEffortSuffix(clean).base : clean).toLowerCase();
  };
  const activeBase = groupKeyOf(currentModel || defHint);
  const groupsByKey = new Map(groups.map((g) => [g.key, g]));
  const currentGroupKey = groupKeyOf(currentModel);
  const defGroupKey = groupKeyOf(defHint);
  const hoveredKeyInit = (currentModel && groupsByKey.get(activeBase)?.key) || groups[0]?.key || '';

  activeRosterPopState = {
    scope,
    anchorEl,
    selectEl: selectEl || null,
    agent: agent || null,
    idx: idx ?? 0,
    isDraft: !!isDraft,
    memberId: member?.id || '',
    groups,
    defHint,
    currentModel: currentModel || '',
    currentEffort: currentEffort || '',
    hoveredKey: hoveredKeyInit
  };

  if (scope === 'roster') {
    document.querySelectorAll('#groupBannerRoster .group-roster-pill').forEach((el) => {
      el.classList.toggle('open', Number(el.dataset.rosterIdx) === idx);
    });
  }

  const popAvHtml = renderCliAvatarHtml({
    agentId: agent?.id || member?.agentId || '',
    handle: member?.effectiveHandle || member?.memberHandle || agent?.handle || '',
    name: agent?.name || member?.agentName || title,
    color: member?.agentColor || agent?.color || '#6366F1',
    size: 24,
    circle: true,
    active: false
  });

  const currentTag = currentModel && !parseProviderModelRoute(currentModel)
    ? splitModelEffortSuffix(currentModel).tag
    : '';
  const resolvedEffForGroup = (grp) => {
    const remembered = getRememberedModelEffort(agent, grp.variants[grp.defaultVariantTag] || grp.id);
    if (grp.key === activeBase && currentEffort) return currentEffort;
    if (grp.key === activeBase && currentTag) return currentTag;
    return remembered || grp.defaultVariantTag || '';
  };

  const renderSubmenuHtml = (st) => {
    if (st.hoveredKey === '__default__') {
      const defEfforts = getAgentSupportedEfforts(agent, defHint).levels;
      if (!defEfforts.length) {
        return effortSubmenuHtml('跟随默认模型', effortOptionHtml('自动跟随默认', '', '', true), '跟随 Agent 全局配置模型');
      }
      const curDefEff = (!st.currentModel && st.currentEffort) || getRememberedModelEffort(agent, defHint) || '';
      const options = [
        effortOptionHtml('跟随 CLI 默认', '', '', !curDefEff),
        ...defEfforts.map((lv) => effortOptionHtml(EFFORT_ZH_NAMES[lv] || lv, '', lv, !st.currentModel && curDefEff === lv))
      ].join('');
      return effortSubmenuHtml(
        `默认模型 · ${shortModelLabel(defHint || '默认')}`,
        options,
        '选定即设为默认思考强度（全局柱体为「自动」时生效）'
      );
    }

    const grp = groupsByKey.get(st.hoveredKey);
    if (!grp) {
      return `<div class="model-effort-subhead">思考强度</div><div class="model-effort-subfoot">悬停左侧模型查看可用思考档位</div>`;
    }
    if (!grp.efforts.length) {
      const targetModelId = grp.defaultTargetId;
      const isSel = st.currentModel.toLowerCase() === targetModelId.toLowerCase();
      return effortSubmenuHtml(
        grp.label,
        effortOptionHtml('直接选用（无思考档位）', targetModelId, '', isSel),
        '该模型未声明可调思考档位'
      );
    }

    const curTag = resolvedEffForGroup(grp);
    const matchesModel = st.currentModel ? currentGroupKey === grp.key : !!st.defHint && defGroupKey === grp.key;
    const options = grp.efforts.map((lv) => effortOptionHtml(
      EFFORT_ZH_NAMES[lv] || lv,
      grp.variants[lv] || grp.defaultTargetId,
      lv,
      matchesModel && curTag === lv
    )).join('');
    return effortSubmenuHtml(grp.label, options, '已选为该角色默认；全局「自动」时直接按此运行');
  };

  const st = activeRosterPopState;
  const isDefaultSel = !st.currentModel;
  const defMetaEff = (!st.currentModel ? st.currentEffort : '') || getRememberedModelEffort(agent, defHint);
  const defMeta = defMetaEff ? `默认 ${shortEffortLabel(defMetaEff)}` : '';
  const defaultLabel = defHint ? `跟随默认 (${shortModelLabel(defHint)})` : '跟随智能体默认';
  const modelButtons = st.groups.map((grp) => {
    const isSel = !!st.currentModel && currentGroupKey === grp.key;
    const effBadge = resolvedEffForGroup(grp);
    const effText = grp.efforts.length ? `默认 ${shortEffortLabel(effBadge) || 'CLI 默认'}` : '默认运行';
    const metaText = grp.providerName ? `来自 ${grp.providerName}${grp.efforts.length ? ` · ${effText}` : ''}` : effText;
    return cascadeModelButtonHtml(grp.key, grp.label, metaText, isSel, st.hoveredKey === grp.key, grp.efforts.length > 0);
  }).join('');
  let renderedSubHtml = renderSubmenuHtml(st);

  pop.classList.add('is-cascading');
  pop.innerHTML =
    `<div class="model-pop-head">` +
      popAvHtml +
      `<div style="min-width:0;flex:1;">` +
        `<div class="model-pop-title">${escapeHtml(title)}</div>` +
        `<div class="model-pop-sub">${escapeHtml(subtitle)}</div>` +
      `</div>` +
      (st.memberId && !st.isDraft && st.scope !== 'hero' ? '<button type="button" class="btn btn-ghost btn-xs" data-change-executor>切换智能体</button>' : '') +
    `</div>` +
    `<div class="model-cascade-grid">` +
      `<div class="model-opt-list">` +
        cascadeModelButtonHtml('__default__', defaultLabel, defMeta, isDefaultSel, st.hoveredKey === '__default__', true) +
        modelButtons +
      `</div>` +
      `<div id="modelEffortSubPane" class="model-effort-sub">${renderedSubHtml}</div>` +
    `</div>`;

  const subPane = pop.querySelector('#modelEffortSubPane');
  const rowsByKey = new Map([...pop.querySelectorAll('[data-cascade-model]')].map((el) => [el.dataset.cascadeModel, el]));
  let hoveredRow = rowsByKey.get(hoveredKeyInit) || null;
  activeRosterPopState.refreshSub = () => {
    const current = activeRosterPopState;
    if (!current) return;
    const html = renderSubmenuHtml(current);
    if (subPane && html !== renderedSubHtml) {
      subPane.innerHTML = html;
      renderedSubHtml = html;
    }
    const nextRow = rowsByKey.get(current.hoveredKey) || null;
    if (hoveredRow !== nextRow) {
      hoveredRow?.classList.remove('hovered');
      nextRow?.classList.add('hovered');
      hoveredRow = nextRow;
    }
  };
  pop.hidden = false;
  const rect = anchorEl.getBoundingClientRect();
  const popW = Math.min(468, window.innerWidth - 20);
  const popH = Math.min(350, pop.scrollHeight || 280);
  const spaceBelow = window.innerHeight - rect.bottom - 10;
  const top = spaceBelow >= popH || spaceBelow >= rect.top
    ? Math.min(window.innerHeight - popH - 8, rect.bottom + 6)
    : Math.max(8, rect.top - popH - 6);
  const left = Math.min(window.innerWidth - popW - 8, Math.max(8, rect.left));
  pop.style.left = `${left}px`;
  pop.style.top = `${top}px`;
}

function renderGroupWorkspace(workspacePath) {
  const isLocked = isCurrentRoomWorkspaceLocked();
  if ($('groupBannerWsLabel')) $('groupBannerWsLabel').textContent = basename(workspacePath);
  if ($('groupBannerWsBtn')) {
    const wsBtn = $('groupBannerWsBtn');
    wsBtn.disabled = isLocked;
    wsBtn.classList.toggle('ws-locked', isLocked);
    const caret = wsBtn.querySelector('.pill-caret');
    if (caret) caret.textContent = isLocked ? '🔒' : '▾';
    wsBtn.title = isLocked
      ? '对话已开始，当前工作区已锁定（如需切换请在左侧工作区新建对话）'
      : '点击选择或切换当前群聊的工作区';
  }
  if ($('groupWsLockHint')) $('groupWsLockHint').hidden = !isLocked;
}

function memberHandle(m) {
  return m?.effectiveHandle || m?.memberHandle || m?.agentHandle || '';
}

function memberName(m) {
  return m?.effectiveName || m?.displayName || m?.agentName || '';
}

function usedMemberHandles(members, excludeIdx = -1) {
  return new Set((members || []).filter((_, i) => i !== excludeIdx)
    .map((m) => memberHandle(m).toLowerCase()).filter(Boolean));
}

function memberDisplay(m, size) {
  const effHandle = memberHandle(m);
  const effName = memberName(m);
  const avatar = renderCliAvatarHtml({
    agentId: m.agentId, handle: effHandle, name: m.agentName || effName,
    color: m.agentColor, size, circle: true, active: false
  });
  return { effHandle, effName, avatar };
}

function renderGroupRoomChrome(room, members = room.members) {
  const isDraft = room === state.draftRoom;
  const { groupMode, maxAutoHops, workspacePath, branchName } = room;
  const useWorktree = isDraft ? room.useWorktree : !!room.worktreePath;
  renderGroupWorkspace(workspacePath);
  if ($('groupBannerWtBtn')) {
    const btn = $('groupBannerWtBtn');
    const activeWt = !!(useWorktree || branchName);
    btn.classList.toggle('active', activeWt);
    btn.textContent = branchName ? `🌿 ${branchName}` : (activeWt ? '🌿 Worktree 分支' : '💻 本地目录');
    btn.disabled = !isDraft;
    btn.title = isDraft
      ? '点击切换是否基于 Git Worktree 独立分支开启此群聊'
      : (activeWt ? `当前运行在独立分支 ${branchName || 'Worktree'}` : '当前群聊运行在主工作区目录');
  }
  if ($('groupBannerStageGateBtn')) {
    const gateBtn = $('groupBannerStageGateBtn');
    const gateOn = !!room.requireStageApproval;
    gateBtn.classList.toggle('active', gateOn);
    gateBtn.textContent = gateOn ? '🚦 阶段确认: 开' : '🚦 阶段确认: 关';
    gateBtn.title = gateOn
      ? '已开启：规划/设计完成进入开发阶段前会暂停等待你的确认（点击可关闭）'
      : '未开启：点击开启后会在进入编码开发阶段前暂停等待你的确认';
  }
  $('groupModeSelect').value = groupMode || 'mention';
  syncCustomSelect($('groupModeSelect'));
  $('groupBannerMeta').textContent = `${describeHopLimit(maxAutoHops)} · ${members.length} 位角色`;
  $('groupDraftBadge').hidden = !isDraft;
  $('groupBannerRoster').innerHTML = members.map((m, idx) => {
    const { effName, effHandle, avatar: avatarHtml } = memberDisplay(m, 18);
    const effModel = m.modelOverride || m.agentDefaultModel || m.agentCliDefaultModel || '';
    const mAgent = state.agents.find((x) => x.id === m.agentId);
    const effTag = m.reasoningEffortOverride || getRememberedModelEffort(mAgent, effModel);
    const mShort = effModel
      ? ` · ${shortModelLabel(effModel)}${effTag ? `·${shortEffortLabel(effTag)}` : ''}`
      : (effTag ? ` · ${shortEffortLabel(effTag)}` : '');
    return `<button class="group-roster-pill" data-roster-idx="${idx}" data-roster-member-id="${escapeHtml(m.id || '')}" data-roster-is-draft="${isDraft ? '1' : '0'}" data-roster-agent-id="${escapeHtml(m.agentId)}" data-roster-name="${escapeHtml(effName)}" title="${escapeHtml(`点击快捷切换 ${effName} (@${effHandle}) 的模型${effModel ? ` [当前: ${effModel}]` : ''}`)}" type="button">` +
      avatarHtml +
      `<span>@${escapeHtml(effHandle)}${m.isModerator ? '★' : ''}</span><span style="opacity:0.68">${escapeHtml(mShort)}</span><span class="roster-model-caret">▾</span>` +
      `</button>`;
  }).join('');
}

function buildGroupWelcomeRolesHtml(members) {
  return members.map((m) => {
    const { effName, effHandle, avatar: roleAvHtml } = memberDisplay(m, 20);
    const effModel = m.modelOverride || m.agentDefaultModel || m.agentCliDefaultModel || '默认模型';
    return `<button class="group-welcome-role" data-welcome-mention="@${escapeHtml(effHandle)} " type="button">` +
      `<div style="display:flex;justify-content:space-between;align-items:center;gap:6px;">` +
        `<span style="display:inline-flex;align-items:center;gap:7px;font-weight:600;font-size:12.8px;">${roleAvHtml}<span>${escapeHtml(effName)}</span></span>` +
        `<span style="font-size:11px;color:#a5b4fc;font-family:var(--font-mono);">@${escapeHtml(effHandle)}${m.isModerator ? ' ★' : ''}</span>` +
      `</div>` +
      `<div style="font-size:11px;color:var(--text-muted);margin-top:3px;">${escapeHtml(m.agentName)} · ${escapeHtml(shortModelLabel(effModel))}</div>` +
    `</button>`;
  }).join('');
}

function buildGroupWelcomeCardHtml(title, description, groupMode, maxAutoHops, workspacePath, useWorktree, members, isDraft) {
  return `<div class="group-welcome-card">` +
    `<div class="group-welcome-head">` +
      `<div>` +
        `<div class="group-welcome-title">👥 ${escapeHtml(title)}${isDraft ? ' <span class="group-draft-badge">未建房草稿</span>' : ''}</div>` +
        `<div class="group-welcome-sub">${escapeHtml(description || `${MODE_LABELS[groupMode] || groupMode} · ${describeHopLimit(maxAutoHops)}`)}</div>` +
      `</div>` +
    `</div>` +
    `<div class="group-welcome-roles">${buildGroupWelcomeRolesHtml(members)}</div>` +
  `</div>`;
}

function renderDraftRoom() {
  const draft = state.draftRoom;
  if (!draft) { renderHeroState(); return; }
  const project = workspace.projectKey(draft.workspacePath);
  if (draft.composerProject !== project) {
    draft.composerProject = project;
    draft.composerRoom = workspace.draftRoomKey();
    switchComposer(`${draft.composerRoom}|${project}`);
  }
  dispatchHub?.hide();

  const isGroup = draft.kind === 'group';
  $('heroView').hidden = true;
  $('timelineWrap').hidden = false;

  $('convTitle').textContent = draft.title || (isGroup ? '新建群聊' : '新建单聊');
  $('convTitle').classList.add('editable');
  $('convBranchPill').hidden = !draft.useWorktree;
  $('convBranchPill').textContent = draft.useWorktree ? '待创建 Worktree' : '';

  if (isGroup) {
    setHopLimitSelectValue($('maxHopsSelect'), draft.maxAutoHops ?? 3);
    renderGroupRoomChrome(draft);
    renderMembersPaneFromList(draft.members, true);
    renderMentionChipsFromList(draft.members, true);
    $('timeline').innerHTML = buildGroupWelcomeCardHtml(
      draft.title,
      draft.description,
      draft.groupMode,
      draft.maxAutoHops,
      draft.workspacePath,
      draft.useWorktree,
      draft.members,
      true
    );
    updateContextControls('draft-group');
  } else {
    const m = draft.members[0];
    const ag = m ? state.agents.find((a) => a.id === m.agentId) : null;
    syncDirectChatSelectors(m);
    $('mentionChips').innerHTML = '';
    const directAvHtml = renderCliAvatarHtml({
      agentId: m?.agentId,
      handle: m?.agentHandle,
      name: m?.agentName,
      color: m?.agentColor,
      size: 24,
      circle: true,
      active: false
    });
    $('timeline').innerHTML =
      `<div class="group-welcome-card">` +
        `<div class="group-welcome-title" style="display:flex;align-items:center;gap:8px;">${directAvHtml}<span>${escapeHtml(draft.title || ag?.name || '新建单聊')}</span> <span class="group-draft-badge">未建房草稿</span></div>` +
        `<div class="group-welcome-sub" style="margin-top:4px;">当前对话智能体：${escapeHtml(m?.agentName || '')} (@${escapeHtml(m?.agentHandle || '')})</div>` +
        `<div style="display:flex;align-items:center;gap:6px;flex-wrap:wrap;margin-top:8px;">` +
          `<button class="ws-pill-btn" data-open-ws-picker="draft" type="button" title="点击选择或切换本次单聊的工作区">📁 ${escapeHtml(basename(draft.workspacePath))} <span class="pill-caret">▾</span></button>` +
          `<button class="wt-pill-btn ${draft.useWorktree ? 'active' : ''}" data-toggle-draft-wt="1" type="button">${draft.useWorktree ? '🌿 Worktree 隔离' : '💻 本地目录'}</button>` +
        `</div>` +
        `<div style="font-size:11.5px;color:var(--text-muted);margin-top:10px;">发送首条消息后即正式创建单聊会话。输入栏右下角可随时切换智能体与模型，并无缝延续上下文。</div>` +
      `</div>`;
    updateContextControls('draft-direct');
  }

  $('composerInput').placeholder = isGroup
    ? '在群聊中发言… @ 点名角色或引用文件，/ 输入命令，Ctrl+V 粘贴截图，支持拖拽文件'
    : '输入消息开始单聊… @ 引用文件，/ 输入命令，Ctrl+V 粘贴截图，支持拖拽文件';

  workspace.restore(draft.composerRoom);
  renderAttachmentStrips();
  updateWorkspaceBreadcrumb();
  updateRunningUi();
  $('composerInput').focus();
}

function emptyTimelineHtml(d) {
  const c = d.conversation;
  if (c.kind === 'group') {
    return buildGroupWelcomeCardHtml(c.title, '', c.groupMode, c.maxAutoHops, c.workspacePath, !!c.worktreePath, d.members, false);
  }
  const m = d.members[0];
  return `<div class="group-welcome-card">` +
    `<div class="group-welcome-title">💬 ${escapeHtml(c.title)}</div>` +
    `<div class="group-welcome-sub" style="margin-top:4px;">智能体：${escapeHtml(m?.agentName || '')} (@${escapeHtml(m?.agentHandle || '')})</div>` +
    `<div style="display:flex;align-items:center;gap:6px;flex-wrap:wrap;margin-top:8px;">` +
      `<button class="ws-pill-btn" data-open-ws-picker="active" type="button" title="点击切换当前会话工作区">📁 ${escapeHtml(basename(c.workspacePath))} <span class="pill-caret">▾</span></button>` +
    `</div></div>`;
}

function renderActiveConversation({ previous = null, scroll } = {}) {
  const d = state.detail;
  if (!d) {
    if (state.draftRoom) renderDraftRoom();
    else renderHeroState();
    return;
  }
  const c = d.conversation;
  const pc = previous?.conversation || {};
  const isGroup = c.kind === 'group';
  const full = !previous || pc.id !== c.id;
  const tl = $('timeline');
  const targetScroll = scroll || (tl.dataset.conversationId === String(c.id) ? 'auto' : 'bottom');
  const membersChanged = full || !sameSnapshot(previous.members, d.members);
  const groupChromeChanged = ['groupMode', 'maxAutoHops', 'workspacePath', 'branchName', 'worktreePath', 'requireStageApproval']
    .some(key => c[key] !== pc[key]);
  const firstAgentChanged = previous?.members?.[0]?.agentId !== d.members[0]?.agentId ||
    previous?.members?.[0]?.modelOverride !== d.members[0]?.modelOverride;
  const messagesChanged = !previous || (previous.messages !== d.messages &&
    (previous.messages.length !== d.messages.length || previous.messages.some((m, i) => m !== d.messages[i])));
  const hadMessages = (previous?.messages || []).length > 0;

  if (full || c.title !== pc.title) {
    $('convTitle').textContent = c.title;
    $('convTitle').classList.add('editable');
  }
  if (full || c.branchName !== pc.branchName) {
    $('convBranchPill').hidden = !c.branchName;
    $('convBranchPill').textContent = c.branchName || '';
  }
  if (full || membersChanged) renderMembersPane();
  else if (isGroup && groupChromeChanged) renderGroupRoomChrome(c, d.members);
  if (isGroup && (full || c.maxAutoHops !== pc.maxAutoHops)) setHopLimitSelectValue($('maxHopsSelect'), c.maxAutoHops);
  if (!isGroup && (full || pc.kind !== c.kind || firstAgentChanged)) syncDirectChatSelectors(d.members[0]);

  if (full || c.workspacePath !== pc.workspacePath || c.worktreePath !== pc.worktreePath ||
      previous.running !== d.running || (previous.messages.length > 0) !== (d.messages.length > 0)) {
    updateWorkspaceBreadcrumb();
    if (isGroup) renderGroupWorkspace(c.workspacePath);
  }
  if (!full && !hadMessages && d.messages.length > 0) closeWorkspacePopover();
  if (full || !sameSnapshot(previous.tasks, d.tasks)) renderTasksPane();
  if (full || !sameSnapshot(previous.pendingApprovals, d.pendingApprovals)) renderApprovalsBanner();
  if (full || membersChanged || messagesChanged || previous.running !== d.running ||
      !sameSnapshot(previous.queuedMessages, d.queuedMessages)) updateRunningUi();
  else if (previous.progress !== d.progress) renderRemainingSteps();

  $('heroView').hidden = true;
  $('timelineWrap').hidden = false;
  if (full || c.kind !== pc.kind) updateContextControls(isGroup ? 'group' : 'direct');
  if (full || membersChanged) renderMentionChips();
  if (full) renderAttachmentStrips();
  renderTimeline(targetScroll);
  if (full || messagesChanged || membersChanged || previous.running !== d.running || previous.progress !== d.progress)
    dispatchHub?.sync({ isGroup, isRunning: state.isRunning, detail: d });

  const placeholder = isGroup
    ? '在群聊中发言… @ 点名角色或引用文件，/ 输入命令，Ctrl+V 粘贴截图，支持拖拽文件'
    : '输入消息… @ 引用文件，/ 输入命令，Ctrl+V 粘贴截图，支持拖拽文件';
  if ($('composerInput').placeholder !== placeholder) $('composerInput').placeholder = placeholder;
}
function renderMentionChipsFromList(members, isGroup) {
  if (!isGroup || !Array.isArray(members) || members.length === 0) {
    $('mentionChips').innerHTML = '';
    return;
  }
  const chips = members.map((m) => {
    const { effName, effHandle, avatar: chipAv } = memberDisplay(m, 16);
    const eff = m.modelOverride || m.agentDefaultModel || m.agentCliDefaultModel || '';
    const mTag = eff ? `<span class="chip-model-tag">· ${escapeHtml(shortModelLabel(eff))}</span>` : '';
    const warn = m.agentAuthStatus === 'logged_out'
      ? `<span class="chip-auth-warn" data-open-auth-settings="1" title="该 CLI 未登录，点击前往设置登录">⚠未登录</span>`
      : '';
    const titleLabel = m.displayName ? `${m.displayName} (${m.agentName})` : m.agentName;
    return `<button class="chip-btn" data-insert-mention="@${escapeHtml(effHandle)} " title="${escapeHtml(titleLabel)}" type="button">` +
      chipAv +
      `@${escapeHtml(effHandle)}${m.displayName ? ` ${escapeHtml(effName)}` : ''}${m.isModerator ? ' ★' : ''}${mTag}${warn}` +
      `</button>`;
  });
  chips.push(`<button class="chip-btn" data-insert-mention="@all " type="button">@all 全员</button>`);
  $('mentionChips').innerHTML = chips.join('');
}

function renderMentionChips() {
  const room = state.detail?.conversation || state.draftRoom;
  renderMentionChipsFromList(state.detail?.members || room?.members, room?.kind === 'group');
}

function imagePreviewButton(url, name, className) {
  const src = escapeHtml(url);
  const caption = escapeHtml(name || '附件');
  return `<button type="button" class="image-preview-btn" aria-label="预览图片 ${caption}" data-lightbox-url="${src}" data-lightbox-name="${caption}"><img src="${src}" alt="" class="${className}" /></button>`;
}

function renderAttachmentStrips() {
  const pending = composerDraft().uploads || 0;
  const html = [
    pending ? `<span class="attach-chip" role="status">正在上传 ${pending} 个附件…</span>` : '',
    ...state.pendingFiles.map((fp, i) =>
      `<span class="attach-chip"><span>📄 ${escapeHtml(fp)}</span>` +
      `<button class="attach-remove" data-remove-file="${i}" type="button">✕</button></span>`
    ),
    ...state.pendingAttachments.map((att, i) =>
      att.kind === 'image'
        ? `<span class="attach-chip">${imagePreviewButton(att.url, att.fileName, 'attach-thumb')}` +
          `<span>${escapeHtml(att.fileName)}</span>` +
          `<button class="attach-remove" data-remove-att="${i}" type="button">✕</button></span>`
        : `<span class="attach-chip"><span>📎 ${escapeHtml(att.fileName)}</span>` +
          `<button class="attach-remove" data-remove-att="${i}" type="button">✕</button></span>`
    )
  ].join('');

  const has = html.length > 0;
  ['heroAttachRow', 'dockAttachRow'].forEach((id) => {
    const el = $(id);
    if (!el) return;
    el.hidden = !has;
    el.innerHTML = html;
  });
  persistComposerSession();
}

const olderMessagesButton = '<button type="button" class="btn btn-ghost" data-history="before">查看更早消息</button>';
const newerMessagesButton = '<button type="button" class="btn btn-ghost" data-history="after">查看后续消息</button>';
const renderedCards = new WeakMap();
const welcomeCache = new WeakMap();
let scrollRemainder = 0;

function htmlElement(html) {
  const template = document.createElement('template');
  template.innerHTML = html.trim();
  return template.content.firstElementChild;
}

// Keep offscreen text searchable. Build rich markup and tool rows close to the viewport.
const upcomingReplies = new IntersectionObserver(entries => {
  for (const entry of entries) if (entry.isIntersecting) showReply(entry.target);
}, { root: $('timeline'), rootMargin: '100% 0px' });

function showReply(card) {
  upcomingReplies.unobserve(card);
  const body = card.querySelector(':scope > .msg-body[data-deferred]');
  if (!body || !card.isConnected) return;
  if (body.dataset.deferred === 'trace') {
    body.remove();
    card.classList.remove('long-reply');
    thinkingTrace.restore(renderedCards.get(card).message, card);
    return;
  }
  delete body.dataset.deferred;
  body.innerHTML = renderMarkdown(body.textContent);
}

function makeTimelineContext(d) {
  const isGroup = d.conversation.kind === 'group';
  const turnAgents = isGroup && !state.isRunning ? getLastTurnMessages(d).filter(m => m.senderType === 'agent') : [];
  const lastTurnAgent = turnAgents.at(-1);
  return {
    isGroup,
    pins: new Set(d.pins || []),
    requirements: new Set(d.projectRequirements || []),
    checkpoints: new Map((d.checkpoints || []).map(cp => [cp.messageId, cp])),
    retryIds: retryableMessages(d),
    summaryId: lastTurnAgent?.id ?? null,
    summaryHtml: lastTurnAgent ? buildArchivedSummaryCardHtml(d, lastTurnAgent.id) : ''
  };
}

function cardRenderEntry(m, ctx) {
  return {
    message: m.status === 'streaming' ? { ...m } : m,
    member: m.senderType === 'agent' ? agentSwitch.matchMessageToMember(m, state.detail.members) : null,
    isGroup: ctx.isGroup, agents: state.agents,
    pinned: ctx.pins.has(m.id), requirement: ctx.requirements.has(m.id),
    cp: ctx.checkpoints.get(m.id)?.id, retry: ctx.retryIds.has(m.id),
    summary: m.id === ctx.summaryId ? ctx.summaryHtml : ''
  };
}

// Preserve open code blocks. The trace module restores its own live view and updates the header.
function refreshCard(card, msg, entry, previous) {
  upcomingReplies.unobserve(card);
  const active = card.contains(document.activeElement) ? document.activeElement : null;
  const action = active?.getAttributeNames().find(name => name.startsWith('data-'));
  const bodySelector = ':scope > .msg-body:not([data-deferred="trace"]), .user-bubble > .msg-body, .system-msg-line > .msg-body';
  const body = card.querySelector(bodySelector);
  const next = htmlElement(renderMessageCard(msg, entry, !!body));
  const slot = body && next.querySelector(bodySelector);
  if (slot) {
    if (previous?.content !== msg.content) {
      delete body.dataset.deferred;
      paintMarkdown(body, msg.content || '');
    }
    slot.replaceWith(body);
  }
  card.className = next.className;
  card.style.cssText = next.style.cssText;
  card.replaceChildren(...next.childNodes);
  if (active?.isConnected) active.focus({ preventScroll: true });
  else if (action) card.querySelector('[' + CSS.escape(action) + ']')?.focus({ preventScroll: true });
}

function renderTimeline(scroll = 'bottom') {
  const d = state.detail;
  if (!d) return;
  const tl = $('timeline');
  const sameRoom = tl.dataset.conversationId === String(d.conversation.id);
  const mode = scroll === 'auto' ? (!sameRoom || isTimelineNearBottom() ? 'bottom' : 'preserve') : scroll;
  const oldTop = mode === 'preserve' ? tl.scrollTop : 0;
  const anchors = [];
  if (sameRoom && mode === 'preserve') {
    const box = tl.getBoundingClientRect();
    for (const el of tl.children) {
      const rect = el.getBoundingClientRect();
      if (rect.top > box.bottom) break;
      if (rect.bottom > box.top + 1) anchors.push({ el, top: rect.top });
      if (anchors.length >= 5) break;
    }
  }
  const ctx = makeTimelineContext(d);
  const byKey = new Map();
  if (sameRoom) {
    for (const el of tl.children) {
      const key = el.dataset.msgId ? 'm:' + el.dataset.msgId :
        el.dataset.history || (el.classList.contains('group-welcome-card') ? 'welcome' : '');
      if (key && !byKey.has(key)) byKey.set(key, el);
    }
  }
  const desired = [];
  const touched = [];
  if (!d.messages.length) {
    const html = emptyTimelineHtml(d);
    const existing = byKey.get('welcome');
    const node = existing && welcomeCache.get(existing) === html ? existing : htmlElement(html);
    welcomeCache.set(node, html);
    desired.push(node);
  } else {
    if (d.hasOlder) desired.push(byKey.get('before') || htmlElement(olderMessagesButton));
    // Parse a new page in one batch. Later snapshots keep the controls and open code blocks in place.
    const entries = d.messages.map(msg => cardRenderEntry(msg, ctx));
    const empty = !tl.firstChild;
    const edge = mode === 'top' ? 0 : d.messages.length - 1;
    const liveBody = msg => msg.senderType === 'agent' && msg.status === 'streaming' && !!msg.content;
    const markup = (msg, i) => renderMessageCard(msg, entries[i], liveBody(msg), mode !== 'preserve' && i !== edge);
    if (empty) tl.innerHTML = d.messages.map(markup).join('');

    for (const [i, msg] of d.messages.entries()) {
      const entry = entries[i];
      let card = empty ? tl.children[i] : byKey.get('m:' + msg.id);
      const prev = renderedCards.get(card);
      if (!sameSnapshot(prev, entry)) {
        if (prev) refreshCard(card, msg, entry, prev.message);
        else {
          card ??= htmlElement(markup(msg, i));
          if (liveBody(msg)) {
            const body = card.querySelector(':scope > .msg-body');
            if (body) paintMarkdown(body, msg.content);
          }
        }
        renderedCards.set(card, entry);
        touched.push([card, msg]);
      }
      desired.push(card);
    }
    if (d.hasNewer) desired.push(byKey.get('after') || htmlElement(newerMessagesButton));
  }
  tl.dataset.conversationId = String(d.conversation.id);
  const used = new Set(desired.filter(node => node.parentNode === tl));
  const keepIds = new Set(d.messages.map(m => String(m.id)));
  for (const child of [...tl.childNodes]) {
    if (child.nodeType === 1 && used.has(child)) continue;
    if (child.nodeType === 1) upcomingReplies.unobserve(child);
    if (child.dataset?.msgId && (!sameRoom || !keepIds.has(child.dataset.msgId)))
      thinkingTrace.discard(Number(child.dataset.msgId));
    child.remove();
  }
  let cursor = tl.firstChild;
  for (const node of desired) {
    if (node === cursor) cursor = cursor.nextSibling;
    else tl.insertBefore(node, cursor);
  }
  for (const [card, msg] of touched) {
    if (card.querySelector(':scope > [data-deferred]')) upcomingReplies.observe(card);
    else thinkingTrace.restore(msg, card);
  }

  if (mode === 'bottom') {
    tl.scrollTop = tl.scrollHeight;
    scrollRemainder = 0;
  } else if (mode === 'top') {
    tl.scrollTop = 0;
    scrollRemainder = 0;
  } else {
    const found = anchors.find(item => item.el.isConnected);
    if (found) {
      const target = tl.scrollTop + found.el.getBoundingClientRect().top - found.top + scrollRemainder;
      tl.scrollTop = target;
      scrollRemainder = Math.abs(target - tl.scrollTop) < 1 ? target - tl.scrollTop : 0;
    } else {
      tl.scrollTop = oldTop;
      scrollRemainder = 0;
    }
  }
  updateScrollBottomButton();
}
let pageVersion = 0;
async function loadMessagePage(direction, cursor) {
  const id = state.activeId;
  const version = ++pageVersion;
  const page = await api(`/api/conversations/${id}/messages?${direction}=${cursor}`);
  if (state.activeId !== id || version !== pageVersion || !page.messages.length) return false;
  roomRevision++;
  Object.assign(state.detail, page);
  renderTimeline('top');
  // Rejoin with a synchronized snapshot for events received while reading history.
  if (!page.hasNewer && state.eventSource) connectSse(id);
  return true;
}

function findCheckpointForMessage(msgId) {
  return state.detail?.checkpoints?.find((cp) => cp.messageId === msgId) || null;
}

function formatDuration(ms) {
  if (!ms || ms <= 0) return '';
  return ms >= 1000 ? `${(ms / 1000).toFixed(1)}s` : `${ms}ms`;
}

const messageTime = new Intl.DateTimeFormat([], { hour: '2-digit', minute: '2-digit' });
function formatMsgTime(iso) {
  if (!iso) return '';
  const dt = new Date(iso);
  if (Number.isNaN(dt.getTime())) return '';
  return messageTime.format(dt);
}

const liveMsgPhases = new Map(); // msgId -> { phase, startedAtMs }
let liveElapsedTicker = null;
let composerRunStartedAt = 0;
let composerUsageRequestVersion = 0;
let composerUsageRefreshTimer = null;
let composerUsageState = { conversationId: '', data: null, pending: false, loaded: false, failed: false };

function ensureLiveElapsedTicker() {
  if (liveElapsedTicker) return;
  liveElapsedTicker = setInterval(() => {
    const els = document.querySelectorAll('.live-elapsed[data-started-at]');
    if (!els.length && !state.isRunning) {
      clearInterval(liveElapsedTicker);
      liveElapsedTicker = null;
      return;
    }
    const now = Date.now();
    for (const el of els) {
      const st = Number(el.dataset.startedAt || 0);
      if (!st) continue;
      const secs = Math.max(0, Math.floor((now - st) / 1000));
      const mm = String(Math.floor(secs / 60)).padStart(2, '0');
      const ss = String(secs % 60).padStart(2, '0');
      el.textContent = `${mm}:${ss}`;
    }
    if (state.isRunning) renderComposerRunSummary();
  }, 1000);
}

function extractFileChangeSummary(inputStr) {
  if (!inputStr || typeof inputStr !== 'string') return [];
  const files = [];
  try {
    const parsed = JSON.parse(inputStr);
    if (Array.isArray(parsed)) {
      for (const it of parsed) {
        if (typeof it?.path === 'string' && it.path.trim()) files.push(it.path.trim());
      }
    } else if (parsed && typeof parsed === 'object') {
      for (const k of ['path', 'file_path', 'filePath', 'target_file', 'TargetFile', 'AbsolutePath', 'DirectoryPath', 'directory', 'filename']) {
        if (typeof parsed[k] === 'string' && parsed[k].trim()) files.push(parsed[k].trim());
      }
    }
  } catch {}
  return files;
}

function classifyToolCall(t) {
  const nameRaw = String(t?.name || 'tool');
  const n = nameRaw.toLowerCase();
  const inputStr = String(t?.input || '');
  const trimmedInput = inputStr.trim();
  const effectiveInput = trimmedInput === '{}' ? '' : trimmedInput;
  const colonIdx = nameRaw.indexOf(':');
  const colonFallback = !effectiveInput && colonIdx > 0 ? nameRaw.slice(colonIdx + 1).trim() : '';
  const paths = extractFileChangeSummary(effectiveInput);
  const firstFile = paths[0] ? basename(paths[0]) : '';

  if (/web_?search|search_?web|google_search/.test(n) || /web_?fetch|fetch_?url|read_url|open_url/.test(n)) {
    let target = effectiveInput;
    try {
      const data = JSON.parse(effectiveInput);
      target = data?.query || data?.url || data?.queries?.join(', ') || data?.Query || data?.Url || effectiveInput;
    } catch {}
    return n.includes('search')
      ? { cat: 'web', verb: '网页搜索', target: target || colonFallback }
      : { cat: 'fetch', verb: '网页获取', target: target || colonFallback };
  }
  if (n.includes('file_change') || n.includes('edit') || n.includes('write') || n.includes('replace_file') || n.includes('patch') || n === 'multiedit') {
    const target = paths.length > 1 ? `${firstFile} 等 ${paths.length} 个文件` : (firstFile || colonFallback || '');
    return { cat: 'edit', icon: '✏️', verb: '修改文件', target };
  }
  if (n.includes('read') || n.includes('view_file') || n === 'cat') {
    return { cat: 'read', icon: '📖', verb: '读取文件', target: firstFile || colonFallback || '' };
  }
  if (n.includes('grep') || n.includes('glob') || n.includes('find') || n.includes('search') || n.includes('list_dir')) {
    let query = firstFile;
    if (!query && effectiveInput) {
      try {
        const obj = JSON.parse(effectiveInput);
        query = obj?.pattern || obj?.query || obj?.Query || obj?.Pattern || '';
      } catch {}
    }
    return { cat: 'search', icon: '🔍', verb: '检索代码', target: query || colonFallback || '' };
  }
  if (n === 'bash' || n.includes('command') || n.includes('shell') || n.includes('terminal') || n.includes('pwsh') || n.includes('powershell')) {
    let command = effectiveInput;
    let description = '';
    if (effectiveInput) {
      try {
        const obj = JSON.parse(effectiveInput);
        command = String(obj?.command || obj?.CommandLine || obj?.cmd || '').trim();
        description = String(obj?.description || obj?.summary || obj?.label || '').trim();
      } catch {}
    }
    if (/(?:^|[;&|\s])(?:rg|grep|git\s+grep|findstr|fd)(?:\s|$)/i.test(command)) {
      return { cat: 'search', icon: '🔍', verb: '检索代码', target: (description || command || colonFallback).slice(0, 300) };
    }
    if (/(?:^|[;&|\s])(?:Get-Content|gc|cat|type|sed|head|tail)(?:\s|$)/i.test(command)) {
      return { cat: 'read', icon: '📖', verb: '读取文件', target: (description || firstFile || command || colonFallback).slice(0, 300) };
    }
    return { cat: 'cmd', icon: '⚡', verb: '运行命令', target: (description || command || colonFallback).slice(0, 300) };
  }
  const verb = colonIdx > 0 && !effectiveInput ? nameRaw.slice(0, colonIdx).trim() : nameRaw;
  return { cat: 'tool', icon: '🔌', verb, target: firstFile || colonFallback || '' };
}

function renderToolRefs(inputStr) {
  if (!inputStr || typeof inputStr !== 'string') return '';
  const found = new Set(extractFileChangeSummary(inputStr));
  const winRe = /[A-Za-z]:\\[^"\r\n\t<>|*?]+/g;
  let match;
  while ((match = winRe.exec(inputStr)) !== null && found.size < 3) {
    const path = match[0].replace(/[\\,;.)]+$/, '');
    if (path.length > 3) found.add(path);
  }
  if (!found.size) return '';
  const refs = [...found].slice(0, 3).map(path => buildRefPillHtml({ label: '', rawTarget: path, compact: true }));
  return `<div class="tool-ref-row">${refs.join('')}</div>`;
}

function livePhaseLabel(msg, tools) {
  const phase = liveMsgPhases.get(msg.id)?.phase;
  if (phase === 'reasoning_retry') return '推理用完了输出额度，正在降低思考强度重试';
  const active = tools.findLast(tool => tool.status === 'running');
  if (active) return `正在${classifyToolCall(active).verb}`;
  if (phase === 'responding' || (msg.content && !phase)) return '正在输出回复';
  if (phase === 'tool' || (!phase && tools.length)) return '正在整合结果';
  return '思考中';
}

function buildLiveActivityHtml(msg) {
  if (msg.status !== 'streaming') return '';
  const started = liveMsgPhases.get(msg.id)?.startedAtMs || Date.parse(msg.createdAt) || Date.now();
  if (!liveMsgPhases.has(msg.id)) liveMsgPhases.set(msg.id, { startedAtMs: started });
  ensureLiveElapsedTicker();
  return `<span class="live-phase-title">${escapeHtml(livePhaseLabel(msg, messageTools(msg)))}</span>` +
    `<span class="live-elapsed" data-started-at="${started}">00:00</span>`;
}

function retryableMessages(detail) {
  const ids = new Set();
  if (detail.hasNewer) return ids;
  const seen = new Set();
  for (let i = detail.messages.length - 1; i >= 0; i--) {
    const m = detail.messages[i];
    if (m.senderType === 'user' || (m.senderType === 'system' &&
        (m.senderName === '新会话上下文' || m.senderName === '上下文压缩 (/compact)'))) break;
    if (m.senderType !== 'agent') continue;
    const member = agentSwitch.matchMessageToMember(m, detail.members);
    if (member && !seen.has(member.id) && (m.status === 'error' || m.status === 'cancelled')) ids.add(m.id);
    if (detail.conversation.kind === 'direct') break;
    if (member) seen.add(member.id);
  }
  return ids;
}

function renderMessageCard(m, entry = cardRenderEntry(m, makeTimelineContext(state.detail)), reuseBody = false, deferLong = false) {
  const body = () => reuseBody ? '' : renderMarkdown(m.content || '');
  let cls = 'msg-card';
  if (m.senderType === 'user') cls += ' user-msg';
  else if (m.senderType === 'system') cls += ' system-msg';
  else if (m.senderType === 'agent') cls += ' agent-msg';

  const { member: matchedMember, isGroup, retry: canRetry, cp, pinned, requirement, summary } = entry;
  const timeHtml = m.createdAt ? `<span class="msg-time">${escapeHtml(formatMsgTime(m.createdAt))}</span>` : '';
  const totalTok = (m.inputTokens || 0) + (m.outputTokens || 0);
  const metricParts = [];
  if (m.senderType === 'agent' && m.status === 'completed') {
    const dur = formatDuration(m.durationMs);
    if (dur) metricParts.push(dur);
    if (totalTok > 0) metricParts.push(`${totalTok} tok`);
    if (m.costUsd > 0) metricParts.push(`$${m.costUsd.toFixed(4)}`);
  }
  const metricsHtml = metricParts.length ? `<span class="msg-metrics">${escapeHtml(metricParts.join(' · '))}</span>` : '';
  const actionsHtml = `<span class="msg-action-bar">` +
    (canRetry ? `<button class="msg-mini-btn" data-retry-alternate="${m.id}" type="button">换模型</button>` : '') +
    (m.senderType === 'agent' && m.status !== 'streaming' ? `<button class="msg-mini-btn" data-message-usage="${m.id}" type="button">用量</button>` : '') +
    (m.status !== 'streaming' ? `<button class="msg-mini-btn" data-pin-context="${m.id}" type="button">${pinned ? '取消固定' : '固定记忆'}</button>` : '') +
    (m.senderType === 'user' && m.status !== 'streaming' ? `<button class="msg-mini-btn" data-project-requirement="${m.id}" type="button">${requirement ? '取消项目要求' : '设为项目要求'}</button>` : '') +
    (canRetry ? `<button class="msg-mini-btn" data-retry-msg="${m.id}" title="重试该轮智能体回复" type="button">↻ 重试</button>` : '') +
    (m.senderType === 'user' ? `<button class="msg-mini-btn" data-edit-resend="${m.id}" title="填回输入框重新编辑发送" type="button">✎ 重发</button>` : '') +
    `<button class="msg-mini-btn" data-copy-msg="${m.id}" title="复制整条消息文本" type="button">复制</button>` +
    (cp ? `<button class="msg-mini-btn" data-restore-cp="${escapeHtml(cp)}" title="回滚代码与会话到此处" type="button">↺ 回滚</button>` : '') +
    `<button class="msg-mini-btn" data-fork-msg="${m.id}" title="从此处分叉出独立会话" type="button">⑂ 分叉</button>` +
  `</span>`;

  let atts = [];
  try {
    const attachments = JSON.parse(m.attachmentsJson || '[]');
    if (Array.isArray(attachments)) atts = attachments.filter(a => a && typeof a === 'object');
  } catch {}
  const attachHtml = atts.length
    ? `<div class="msg-attachments">${atts.map((a) =>
        a.kind === 'image' && a.url
          ? imagePreviewButton(a.url, a.fileName, 'msg-img-thumb')
          : (a.filePath || a.path)
            ? buildRefPillHtml({ label: a.fileName || basename(a.filePath || a.path), rawTarget: a.filePath || a.path })
            : `<span class="msg-file-pill">📄 ${escapeHtml(a.fileName)}</span>`
      ).join('')}</div>`
    : '';

  let innerHtml = '';
  let styleAttr = '';
  if (m.senderType === 'user') {
    innerHtml = `<div class="user-bubble"><div class="msg-body">${body()}</div>${attachHtml}</div>` +
      `<div class="msg-footer user-footer">${timeHtml}${actionsHtml}</div>`;
  } else if (m.senderType === 'system') {
    innerHtml = m.senderName === 'model_switch'
      ? `<div class="model-switch-divider"><div class="msw-line"></div><div class="msw-body"><span class="msw-ico" aria-hidden="true">📦</span><span>${escapeHtml(m.content || '')}</span>` +
        `<span class="msw-info" tabindex="0" data-tip="在聊天过程中切换模型可能会影响回复质量，并重新注入/压缩历史上下文。">ⓘ</span></div><div class="msw-line"></div></div>`
      : `<div class="system-msg-line"><span class="system-msg-tag">${escapeHtml(m.senderName || '系统')}</span><div class="msg-body">${body()}</div></div>`;
  } else {
    cls += (isGroup ? ' group-agent-msg' : '');
    let style = '--sender-color:' + escapeHtml(m.senderColor || '#6366F1');
    const avatarHtml = renderCliAvatarHtml({
      agentId: m.senderAgentId || matchedMember?.agentId || '',
      handle: memberHandle(matchedMember),
      name: m.senderName || matchedMember?.agentName || '', color: m.senderColor, size: isGroup ? 24 : 20, circle: true,
      active: m.status === 'streaming'
    });
    const modBadge = isGroup && matchedMember?.isModerator ? '<span class="hop-badge" style="color:#fcd34d;">★ 主持</span>' : '';
    const modelBadge = m.modelUsed ? '<span class="msg-model-pill" title="' + escapeHtml(modelDisplayName(m.modelUsed)) + '">' + escapeHtml(shortModelLabel(m.modelUsed)) + '</span>' : '';
    const hopBadge = isGroup && m.hopDepth > 0 ? '<span class="hop-badge">自动接力 · 第 ' + m.hopDepth + ' 轮</span>' : '';
    const headHtml = '<div class="msg-head' + (isGroup ? '' : ' direct-head') + '"><div class="msg-sender">' +
      avatarHtml + '<span>' + escapeHtml(m.senderName) + '</span>' + modBadge + modelBadge + hopBadge + '</div></div>';
    const traceHtml = thinkingTrace.summary(m, buildLiveActivityHtml(m));
    const tools = traceHtml ? messageTools(m).length : 0;
    const longReply = m.status === 'completed' && !attachHtml && (tools >= 8 || m.content?.length > 1000);
    // Release containment on trace activation so the header can stick to the viewport.
    if (longReply && (!traceHtml || deferLong)) {
      const content = m.content || '';
      const lines = Math.max(1 + (content.match(/\n/g)?.length || 0), Math.ceil(content.length / 65));
      cls += ' long-reply';
      style += `;--reply-height:${64 + (tools + lines) * 32}px`;
    }
    styleAttr = ` style="${style}"`;
    const statusLabel = m.status === 'streaming' && !traceHtml ? livePhaseLabel(m, messageTools(m))
      : m.status === 'error' ? '错误' : m.status === 'cancelled' ? '已取消' : '';
    const statusHtml = statusLabel ? `<span class="msg-status ${escapeHtml(m.status)}">${escapeHtml(statusLabel)}</span>` : '';
    let reply = traceHtml;
    if (longReply && deferLong) {
      reply += `<div class="msg-body" data-deferred="${traceHtml ? 'trace' : 'markdown'}" style="min-height:${tools * 32}px">${escapeHtml(m.content || '')}</div>`;
    } else if (!traceHtml) reply = `<div class="msg-body">${body()}</div>`;
    innerHtml = headHtml + reply + attachHtml + summary +
      (canRetry ? agentSwitch.errorActions(m) : '') +
      `<div class="msg-footer agent-footer${canRetry ? ' has-priority-action' : ''}"><div class="msg-footer-meta">${statusHtml}${metricsHtml}${timeHtml}</div>${actionsHtml}</div>`;
  }
  return `<article class="${cls}" id="message-${m.id}" data-msg-id="${m.id}"${styleAttr}>${innerHtml}</article>`;
}
function isTimelineNearBottom() {
  const tl = $('timeline');
  if (!tl) return true;
  return tl.scrollHeight - tl.scrollTop - tl.clientHeight < 90;
}

function updateScrollBottomButton() {
  const btn = $('btnScrollBottom');
  if (!btn || $('timelineWrap').hidden) { if (btn) btn.hidden = true; return; }
  btn.hidden = isTimelineNearBottom();
}

function patchStreamingMessage(msg, patchKind = 'text', follow = isTimelineNearBottom()) {
  const tl = $('timeline');
  const existing = $('message-' + msg.id);
  if (!existing || msg.status !== 'streaming') return;
  if (tl.firstElementChild?.classList.contains('group-welcome-card')) tl.firstElementChild.remove();

  if (!thinkingTrace.hasTrace(msg)) {
    if (patchKind === 'text') {
      const body = existing.querySelector(':scope > .msg-body');
      if (body) paintMarkdown(body, msg.content || '');
    }
  } else {
    let title = existing.querySelector('.trace-title');
    if (!title) {
      existing.querySelector(':scope > .msg-body')?.remove();
      existing.querySelector('.msg-status.streaming')?.remove();
      existing.querySelector('.msg-head')?.insertAdjacentHTML('afterend', thinkingTrace.summary(msg, buildLiveActivityHtml(msg)));
      title = existing.querySelector('.trace-title');
    } else if (title.textContent === '执行轨迹' && msg.thinking?.trim()) {
      title.textContent = '思考过程';
    }
    thinkingTrace.restore(msg, existing);
  }
  const label = existing.querySelector('.live-phase-title, .msg-status.streaming');
  if (label) {
    const value = livePhaseLabel(msg, messageTools(msg));
    if (value !== label.textContent) label.textContent = value;
  }
  const entry = renderedCards.get(existing);
  if (entry) entry.message = { ...msg };
  if (follow) tl.scrollTop = tl.scrollHeight;
  updateScrollBottomButton();
}
function renderApprovalsBanner() {
  const banner = $('approvalsBanner');
  const pending = state.detail?.pendingApprovals?.filter((a) => a.status === 'pending') || [];
  banner.hidden = pending.length === 0;
  banner.innerHTML = pending.map((a) =>
    `<div class="approval-card" data-apr-id="${escapeHtml(a.id)}">` +
      `<div>` +
        `<div style="font-size:13px;font-weight:600;color:#fde68a;">🛡️ ${escapeHtml(a.agentName)} 请求确认: ${escapeHtml(a.actionTitle)}</div>` +
        `<div class="approval-detail">${escapeHtml(a.detail)}</div>` +
      `</div>` +
      `<div style="display:flex;gap:6px;flex-shrink:0;">` +
        `<button class="btn btn-danger btn-xs" data-deny="${escapeHtml(a.id)}" type="button">拒绝</button>` +
        `<button class="btn btn-primary btn-xs" data-approve="${escapeHtml(a.id)}" type="button">允许执行</button>` +
      `</div>` +
    `</div>`
  ).join('');
}

// ---- SSE Live Events ----

// Snapshots are JSON data. Compare unchanged message objects by reference on subsequent frames.
function sameSnapshot(a, b) {
  if (a === b) return true;
  if (!a || !b || typeof a !== 'object' || typeof b !== 'object') return false;
  if (Array.isArray(a) !== Array.isArray(b)) return false;
  const keys = Object.keys(a);
  return keys.length === Object.keys(b).length && keys.every(key => Object.hasOwn(b, key) && sameSnapshot(a[key], b[key]));
}

function applyRoomSnapshot(next) {
  const previous = state.detail;
  if (previous?.conversation?.id === next.conversation?.id) {
    if (previous.hasNewer)
      Object.assign(next, { messages: previous.messages, checkpoints: previous.checkpoints, hasOlder: previous.hasOlder, hasNewer: true });
    if (next.messages !== previous.messages) {
      const byId = new Map(previous.messages.map(m => [m.id, m]));
      next.messages = next.messages.map(m => sameSnapshot(byId.get(m.id), m) ? byId.get(m.id) : m);
    }
    if (previous.messages.length === next.messages.length && sameSnapshot(previous, { ...next, messages: previous.messages })) {
      const changed = next.messages.filter((msg, i) => msg !== previous.messages[i]);
      if (!changed.length) return;
      // Reconnect can catch up a plain-text stream without rebuilding the timeline or composer.
      if (next.messages.every((msg, i) => {
        const old = previous.messages[i];
        if (old === msg) return true;
        if (msg.status !== 'streaming' || msg.senderType !== 'agent' || thinkingTrace.hasTrace(old) || thinkingTrace.hasTrace(msg)) return false;
        const fields = ({ content, blocksJson, ...metadata }) => metadata;
        return sameSnapshot(fields(old), fields(msg));
      })) {
        state.detail = next;
        for (const msg of changed) patchStreamingMessage(msg);
        renderComposerRunStatus();
        return;
      }
    }
  }
  for (const id of liveMsgPhases.keys()) {
    if (!next.messages.some(m => m.id === id && m.status === 'streaming')) liveMsgPhases.delete(id);
  }
  state.detail = next;
  state.isRunning = next.running;
  if (previous?.running !== next.running) updateSidebarActivity(state.activeId);
  renderActiveConversation({ previous, scroll: 'auto' });
  const messagesChanged = !previous || previous.messages.length !== next.messages.length ||
    previous.messages.some((m, i) => m !== next.messages[i]);
  if (previous?.running !== next.running || messagesChanged) scheduleComposerUsageRefresh();
}
function connectSse(convId) {
  state.eventSource?.close();
  const deleted = new Set();
  const es = new EventSource(`/api/conversations/${convId}/events`);
  state.eventSource = es;
  const selection = selectionVersion;
  const redraws = new Map();
  let frame = 0;
  function scheduleRedraw(msg, kind) {
    const previous = redraws.get(msg.id);
    redraws.set(msg.id, previous === 'text' ? previous : kind);
    if (frame) return;
    frame = requestAnimationFrame(() => {
      frame = 0;
      // Reconnecting in the same room must still paint events already accepted before the reconnect.
      if (selectionVersion !== selection || state.activeId !== convId) return;
      for (const [id, patch] of redraws) {
        const current = findMsg(id);
        if (current?.status === 'streaming') patchStreamingMessage(current, patch);
      }
      redraws.clear();
      dispatchHub?.sync({ isGroup: state.detail?.conversation?.kind === 'group', isRunning: state.isRunning, detail: state.detail });
    });
  }
  function listen(type, handle) {
    es.addEventListener(type, e => {
      if (state.eventSource !== es || state.activeId !== convId) return;
      roomRevision++;
      handle(e);
    });
  }
  listen('sync', e => {
    // An identical snapshot can arrive after a delta but before its pending animation frame.
    deleted.clear();
    applyRoomSnapshot(JSON.parse(e.data));
  });
  function removeMessage(id, render = false) {
    const d = state.detail;
    d.messages = d.messages.filter(m => m.id !== id);
    d.checkpoints = (d.checkpoints || []).filter(c => c.messageId !== id);
    redraws.delete(id);
    liveMsgPhases.delete(id);
    thinkingTrace.discard(id);
    if (render) renderTimeline('preserve');
  }

  function upsertMessage(msg) {
    const d = state.detail;
    const messages = d.messages;
    const index = messages.findIndex(m => m.id >= msg.id);
    if (index >= 0 && messages[index].id === msg.id) {
      const current = messages[index];
      if (msg.status === 'streaming' || sameSnapshot(current, msg)) return false;
      messages[index] = msg;
      renderTimeline('auto');
      return true;
    }
    if (d.hasNewer || (index === 0 && (d.hasOlder || messages.length >= 50))) return false;
    if ($('timelineWrap').hidden) {
      $('heroView').hidden = true;
      $('timelineWrap').hidden = false;
      renderMentionChips();
    }
    const follow = isTimelineNearBottom() || msg.senderType === 'user';
    messages.splice(index < 0 ? messages.length : index, 0, msg);
    if (messages.length > 50) {
      removeMessage(messages[0].id);
      d.hasOlder = true;
    }
    renderTimeline(follow ? 'bottom' : 'preserve');
    if (d.messages.length === 1) {
      closeWorkspacePopover();
      updateWorkspaceBreadcrumb();
      if (d.conversation?.kind === 'group') renderGroupWorkspace(d.conversation.workspacePath);
    }
    return true;
  }
  function updateRoomPart(e) {
    const { members, conversation, notify, reason } = JSON.parse(e.data);
    const previous = state.detail;
    if (!previous) return;
    state.detail = { ...previous, ...(members ? { members } : { conversation }) };
    renderActiveConversation({ previous, scroll: 'auto' });
    if (notify && reason !== 'manual') showToast('已切换执行智能体');
    loadConversations().catch(() => {});
  }
  listen('members_changed', updateRoomPart);
  listen('conversation_changed', updateRoomPart);

  listen('room_status', (e) => {
    const data = JSON.parse(e.data);
    const wasRunning = state.isRunning;
    state.isRunning = state.detail.running = !!data.running;
    if (wasRunning && !state.isRunning) scheduleComposerUsageRefresh();
    updateSidebarActivity(convId);
    updateRunningUi();
    const isGroup = state.detail?.conversation?.kind === 'group';
    dispatchHub?.sync({ isGroup, isRunning: state.isRunning, detail: state.detail });
    if (isGroup && wasRunning !== state.isRunning) renderTimeline('auto');
  });

  function receiveMessage(e) {
    const msg = JSON.parse(e.data);
    if (deleted.has(msg.id)) return;
    if (e.type === 'message_completed') {
      liveMsgPhases.delete(msg.id);
      redraws.delete(msg.id);
      scheduleComposerUsageRefresh();
    }
    if (!upsertMessage(msg)) return;
    updateReplyIndicators();
    renderComposerRunSummary();
    dispatchHub?.sync({ isGroup: state.detail?.conversation?.kind === 'group', isRunning: state.isRunning, detail: state.detail });
  }
  listen('message_started', receiveMessage);
  listen('message_completed', receiveMessage);

  function streamUpdate(e) {
    const { messageId, delta, sepLen = 0, phase, tool } = JSON.parse(e.data);
    const msg = findMsg(messageId);
    if (msg?.status !== 'streaming') return;
    const live = liveMsgPhases.get(messageId) || { startedAtMs: Date.now() };
    if (e.type === 'text_delta') {
      live.hasText ??= !!msg.content?.trim();
      const firstText = !live.hasText && /\S/.test(delta);
      live.hasText ||= firstText;
      thinkingTrace.appendDelta(msg, 'text', delta, sepLen);
      if (firstText && state.isRunning) renderComposerRunStatus();
      live.phase = 'responding';
    } else if (e.type === 'thinking_delta') {
      thinkingTrace.appendDelta(msg, 'thinking', delta);
      live.phase = 'thinking';
    } else if (e.type === 'agent_phase') {
      live.phase = phase;
    } else {
      thinkingTrace.toolUpdate(msg, tool);
      if (e.type === 'tool_call') renderComposerRunSummary();
      live.phase = 'tool';
    }
    liveMsgPhases.set(messageId, live);
    scheduleRedraw(msg, e.type === 'text_delta' ? 'text' : 'activity');
  }
  for (const type of ['text_delta', 'thinking_delta', 'agent_phase', 'tool_call', 'tool_result'])
    listen(type, streamUpdate);

  listen('history_restored', () => {
    // A checkpoint invalidates both the current page and pending requests for older pages.
    pageVersion++;
    state.detail.hasNewer = false;
    connectSse(convId);
  });

  listen('message_deleted', (e) => {
    const { messageId } = JSON.parse(e.data);
    deleted.add(messageId);
    removeMessage(messageId, true);
    updateRunningUi();
    scheduleComposerUsageRefresh();
  });

  listen('checkpoint_created', (e) => {
    const cp = JSON.parse(e.data);
    state.detail.checkpoints = state.detail.checkpoints || [];
    if (!findMsg(cp.messageId)) return;
    if (state.detail.checkpoints.some(x => x.id === cp.id)) return;
    state.detail.checkpoints.push(cp);
    renderTimeline('preserve');
  });

  listen('approval_requested', (e) => {
    const apr = JSON.parse(e.data);
    state.detail.pendingApprovals = state.detail.pendingApprovals || [];
    if (!state.detail.pendingApprovals.some(x => x.id === apr.id)) state.detail.pendingApprovals.push(apr);
    renderApprovalsBanner();
  });

  listen('approval_resolved', (e) => {
    const apr = JSON.parse(e.data);
    if (!state.detail.pendingApprovals) return;
    state.detail.pendingApprovals = state.detail.pendingApprovals.filter((a) => a.id !== apr.id);
    renderApprovalsBanner();
  });

  listen('task_updated', (e) => {
    const task = JSON.parse(e.data);
    const idx = state.detail.tasks.findIndex((t) => t.id === task.id);
    if (idx >= 0) state.detail.tasks[idx] = task;
    else state.detail.tasks.unshift(task);
    renderTasksPane();
  });

  listen('run_progress', e => {
    state.detail.progress = JSON.parse(e.data);
    renderRemainingSteps();
    if (!state.isRunning && state.detail.conversation.kind === 'group') renderTimeline('preserve');
  });
  listen('queue_updated', (e) => {
    const data = JSON.parse(e.data);
    if (state.detail) {
      state.detail.queuedMessages = Array.isArray(data?.items) ? data.items : [];
      renderQueuedMessages();
    }
  });
}

function getQueuedMessages() {
  if (!state.activeId || !state.detail) return [];
  return Array.isArray(state.detail.queuedMessages) ? state.detail.queuedMessages : [];
}

function renderRemainingSteps() {
  const el = $('remainingSteps');
  const progress = state.detail?.progress;
  const stages = Array.isArray(progress?.stages) ? progress.stages : [];
  const ids = stages.flat();
  el.hidden = !state.activeId || state.isRunning || !ids.length || state.detail?.conversation.kind !== 'group';
  if (el.hidden) {
    el.innerHTML = '';
    return;
  }

  const members = state.detail?.members || [];
  const firstStageIds = Array.isArray(stages[0]) ? stages[0] : ids;
  const nextNames = firstStageIds.map((id) => {
    const m = members.find((x) => x.id === id);
    if (!m) return '已移除成员';
    const handle = memberHandle(m);
    return handle ? `${m.effectiveName} (@${handle})` : m.effectiveName;
  });
  const reasonMap = {
    limit: { label: '⏸ 已达接力上限', cls: 'is-warn' },
    rework_limit: { label: '🔁 连续返工熔断', cls: 'is-warn' },
    stage_approval: { label: '🚦 等待阶段确认', cls: 'is-gate' },
    failed: { label: '⚠ 执行失败', cls: 'is-warn' },
    cancelled: { label: '⏹ 已取消', cls: '' },
    interrupted: { label: '⚡ 上次运行中断', cls: 'is-warn' },
    paused: { label: '⏸ 已暂停', cls: '' }
  };
  const reasonMeta = reasonMap[progress.reason] || { label: '⏸ 已暂停', cls: '' };
  const repliedCount = Array.isArray(progress.replied) ? progress.replied.length : 0;
  const extraStages = Math.max(0, stages.length - 1);
  const summaryParts = [
    `${repliedCount} 位已回复`,
    `下一棒：${nextNames.join('、')}`,
    ...(extraStages > 0 ? [`后续 ${extraStages} 阶段`] : [])
  ];
  const mod = members.find((m) => m.isModerator && m.agentEnabled && m.agentInstalled)
    || members.find((m) => m.agentEnabled && m.agentInstalled);
  const canSummarize = !!mod && !(firstStageIds.length === 1 && firstStageIds[0] === mod.id);
  const canAddHops = progress.reason === 'limit' && Number(state.detail?.conversation?.maxAutoHops) > 0;

  let buttonsHtml = '';
  if (progress.reason === 'stage_approval') {
    buttonsHtml =
      `<button class="btn btn-primary btn-xs" data-resume-mode="continue" type="button">✓ 批准并开始开发</button>` +
      (canSummarize ? `<button class="btn btn-ghost btn-xs" data-resume-mode="summarize" type="button">跳过并让主持总结</button>` : '');
  } else {
    buttonsHtml =
      `<button class="btn btn-secondary btn-xs" data-resume-mode="step" type="button">再放行 1 轮</button>` +
      (canAddHops ? `<button class="btn btn-secondary btn-xs" data-resume-mode="add_hops" type="button">加 3 轮继续</button>` : '') +
      `<button class="btn btn-primary btn-xs" data-resume-mode="continue" type="button">继续剩余步骤</button>` +
      (canSummarize ? `<button class="btn btn-ghost btn-xs" data-resume-mode="summarize" type="button">跳过并让主持总结</button>` : '');
  }

  el.innerHTML =
    `<div class="relay-control-bar">` +
      `<div class="relay-control-meta">` +
        `<span class="relay-reason-pill ${reasonMeta.cls}">${escapeHtml(reasonMeta.label)}</span>` +
        `<span class="relay-summary-text">${escapeHtml(summaryParts.join(' · '))}</span>` +
      `</div>` +
      (progress.detail ? `<div class="relay-control-detail">${escapeHtml(progress.detail)}</div>` : '') +
      `<div class="relay-control-actions">${buttonsHtml}</div>` +
    `</div>`;

  const room = state.activeId;
  const allBtns = [...el.querySelectorAll('[data-resume-mode]')];
  allBtns.forEach((btn) => {
    btn.onclick = async () => {
      const mode = btn.dataset.resumeMode || 'continue';
      allBtns.forEach((b) => { b.disabled = true; });
      try {
        const extraParam = mode === 'add_hops' ? '&extraHops=3' : '';
        const res = await postJson(`/api/conversations/${room}/resume?triggerId=${progress.triggerId}&mode=${encodeURIComponent(mode)}${extraParam}`);
        if (typeof res?.maxAutoHops === 'number' && state.detail?.conversation) {
          state.detail.conversation.maxAutoHops = res.maxAutoHops;
          setHopLimitSelectValue($('maxHopsSelect'), res.maxAutoHops);
          if ($('groupBannerMeta')) {
            $('groupBannerMeta').textContent = `${describeHopLimit(res.maxAutoHops)} · ${members.length} 位角色`;
          }
        }
      } finally {
        allBtns.forEach((b) => { b.disabled = false; });
      }
    };
  });
}

function renderQueuedMessages() {
  renderRemainingSteps();
  const strip = $('queuedMsgStrip');
  if (!strip) return;
  const items = getQueuedMessages();
  if (items.length === 0) {
    strip.hidden = true;
    strip.innerHTML = '';
    return;
  }
  strip.hidden = false;
  const recovered = items.some(item => item.recovered && !item.unreadable);
  const primaryTip = state.isRunning
    ? '立即中止当前执行并发送此条插话'
    : '立即发送此条消息';
  const hint = items.every(item => item.unreadable) ? '可手动移除损坏的消息'
    : recovered ? '已暂停的消息需要手动发送，可先撤回编辑'
    : state.isRunning ? '当前步骤完成后自动插话，或点 ⚡ 立即打断'
    : '可立即发送或撤回编辑';

  strip.innerHTML =
    `<div class="queued-strip-head">` +
      `<span class="queued-strip-title">待发送队列 (${items.length})</span>` +
      `<span class="queued-strip-hint">${escapeHtml(hint)}</span>` +
    `</div>` +
    `<div class="queued-strip-list">` +
      items.map((item, idx) => {
        const primaryLabel = state.isRunning ? '⚡ 立即插话' : item.recovered ? '继续发送' : '▶ 立即发送';
        const preview = String(item.content || '').replace(/\s+/g, ' ').trim();
        const attCount = (item.filePaths?.length || 0) + (item.attachments?.length || 0);
        return `<div class="queued-item-row" data-queue-id="${escapeHtml(item.id)}">` +
          `<span class="queued-item-idx">#${idx + 1}</span>` +
          `<span class="queued-item-text" title="${escapeHtml(item.content || '')}">${item.recovered && !item.unreadable ? '已暂停 · ' : ''}${escapeHtml(preview || '(仅附件)')}</span>` +
          (attCount > 0 ? `<span class="queued-item-att">📎 ${attCount}</span>` : '') +
          `<span class="queued-item-actions">` +
            (item.unreadable ? '' :
              `<button class="queued-act-btn is-interject" data-queue-interject="${escapeHtml(item.id)}" title="${escapeHtml(primaryTip)}" type="button">${primaryLabel}</button>` +
              `<button class="queued-act-btn" data-queue-edit="${escapeHtml(item.id)}" title="撤回至输入框继续编辑" type="button">✎ 改写</button>`) +
            `<button class="queued-act-btn is-del" data-queue-delete="${escapeHtml(item.id)}" title="移出队列" type="button">✕</button>` +
          `</span>` +
        `</div>`;
      }).join('') +
    `</div>`;
}

function findMsg(id) {
  return state.detail?.messages.find((m) => m.id === id) || null;
}

function compactTokenCount(value) {
  const count = Math.max(0, Number(value) || 0);
  if (count >= 1_000_000) return (count / 1_000_000).toFixed(1) + 'M';
  if (count >= 10_000) return Math.round(count / 1000) + 'K';
  if (count >= 1_000) return (count / 1000).toFixed(1) + 'K';
  return Math.round(count).toLocaleString();
}

function formatComposerElapsed(milliseconds) {
  const seconds = Math.max(0, Math.floor((Number(milliseconds) || 0) / 1000));
  const hours = Math.floor(seconds / 3600);
  const minutes = Math.floor((seconds % 3600) / 60);
  const remainder = seconds % 60;
  if (hours > 0) return hours + ':' + String(minutes).padStart(2, '0') + ':' + String(remainder).padStart(2, '0');
  return minutes + ':' + String(remainder).padStart(2, '0');
}

function streamingAgents() {
  return (state.detail?.messages || []).filter(m => m.senderType === 'agent' && m.status === 'streaming');
}

function renderComposerRunStatus(streamingMessages = streamingAgents()) {
  const label = $('runningIndicatorText');
  if (!label || !state.isRunning) return;
  const replying = streamingMessages.filter(msg => String(msg.content || '').trim());
  const active = replying.length ? replying : streamingMessages;
  const names = [...new Set(active.map(msg => msg.senderName).filter(Boolean))];
  const prefix = names.length ? names.join('、') + ' ' : '';
  label.textContent = replying.length ? prefix + '正在回复…' : prefix + '思考中…';
}

function refreshComposerUsage(force = false) {
  const conversationId = state.activeId;
  if (!conversationId || !state.detail?.conversation) return;
  if (!force && composerUsageState.conversationId === conversationId &&
      (composerUsageState.pending || composerUsageState.loaded)) return;

  const requestVersion = ++composerUsageRequestVersion;
  const previousData = composerUsageState.conversationId === conversationId ? composerUsageState.data : null;
  composerUsageState = { conversationId, data: previousData, pending: true, loaded: false, failed: false };
  renderComposerUsageDetails();
  api('/api/stats?conversationId=' + encodeURIComponent(conversationId), { silent: true })
    .then(data => {
      if (requestVersion !== composerUsageRequestVersion || state.activeId !== conversationId) return;
      composerUsageState = { conversationId, data, pending: false, loaded: true, failed: false };
      renderComposerMetrics();
    })
    .catch(() => {
      if (requestVersion !== composerUsageRequestVersion || state.activeId !== conversationId) return;
      composerUsageState = { conversationId, data: previousData, pending: false, loaded: true, failed: true };
      renderComposerMetrics();
    });
}

function scheduleComposerUsageRefresh() {
  clearTimeout(composerUsageRefreshTimer);
  composerUsageRefreshTimer = setTimeout(() => {
    composerUsageRefreshTimer = null;
    refreshComposerUsage(true);
  }, 220);
}

function renderComposerUsageDetails() {
  const detail = state.detail;
  const messages = Array.isArray(detail?.messages) ? detail.messages : [];
  const stats = composerUsageState.conversationId === state.activeId ? composerUsageState.data : null;
  const inputTokens = Number(stats?.totalInputTokens ?? messages.reduce((total, msg) => total + (Number(msg.inputTokens) || 0), 0));
  const outputTokens = Number(stats?.totalOutputTokens ?? messages.reduce((total, msg) => total + (Number(msg.outputTokens) || 0), 0));
  const totalTokens = inputTokens + outputTokens;
  const turns = Number(stats?.totalTurns ?? messages.filter(msg => msg.senderType === 'agent' && msg.status !== 'streaming').length);
  const durationMs = Number(stats?.totalDurationMs ?? messages.reduce((total, msg) => total + (Number(msg.durationMs) || 0), 0));
  const costUsd = Number(stats?.totalCostUsd ?? messages.reduce((total, msg) => total + (Number(msg.costUsd) || 0), 0));
  const set = (id, value) => { if ($(id)) $(id).textContent = value; };

  set('conversationUsageLabel', totalTokens > 0 ? compactTokenCount(totalTokens) + ' tok' : '用量详情');
  set('conversationUsageTotal', composerUsageState.pending && !stats ? '读取中…' : totalTokens.toLocaleString() + ' tok');
  set('conversationUsageInput', inputTokens.toLocaleString());
  set('conversationUsageOutput', outputTokens.toLocaleString());
  set('conversationUsageTurns', turns.toLocaleString());
  set('conversationUsageDuration', durationMs > 0 ? formatComposerElapsed(durationMs) : '—');
  set('conversationUsageRate', durationMs > 0 && outputTokens > 0
    ? Math.round(outputTokens / (durationMs / 1000)).toLocaleString() + ' tok/s' : '—');
  set('conversationUsageCost', costUsd > 0 ? '$' + costUsd.toFixed(4) : '—');

  const agents = Array.isArray(stats?.byAgent) ? stats.byAgent : [];
  $('conversationUsageAgents').innerHTML = agents.length
    ? '<div class="conversation-usage-agents-title">按智能体</div>' + agents.map(agent =>
      '<div class="conversation-usage-agent"><span>' + escapeHtml(agent.agentName || '智能体') + ' · ' + (Number(agent.turns) || 0) + ' 轮</span>' +
      '<span>' + ((Number(agent.totalInputTokens) || 0) + (Number(agent.totalOutputTokens) || 0)).toLocaleString() + ' tok</span></div>'
    ).join('')
    : composerUsageState.failed && !stats ? '<div class="conversation-usage-unavailable">暂时无法读取会话用量</div>' : '';
}

function renderComposerMetrics() {
  const panel = $('conversationMetrics');
  if (!panel) return;
  const activeConversation = !!state.activeId && !!state.detail?.conversation;
  panel.hidden = !activeConversation;
  if (!activeConversation) {
    $('conversationUsageDetails').open = false;
    return;
  }

  refreshComposerUsage();
  renderComposerRunSummary();
  renderComposerUsageDetails();
}

function renderComposerRunSummary() {
  if (!state.detail) return;
  const summary = $('conversationRunSummary');
  if (state.isRunning) {
    const replies = getLastTurnMessages(state.detail).filter(msg => msg.senderType === 'agent');
    const elapsed = composerRunStartedAt ? Date.now() - composerRunStartedAt : 0;
    const toolCount = replies.reduce((total, msg) => total + messageTools(msg).length, 0);
    summary.textContent = replies.length
      ? '本轮 ' + replies.length + ' 个回复 · ' + toolCount + ' 次工具 · ' + formatComposerElapsed(elapsed)
      : '本轮正在调度 · ' + formatComposerElapsed(elapsed);
  } else {
    const messages = state.detail.messages || [];
    const stats = composerUsageState.conversationId === state.activeId ? composerUsageState.data : null;
    const turns = Number(stats?.totalTurns ?? messages.filter(msg => msg.senderType === 'agent' && msg.status !== 'streaming').length);
    const durationMs = Number(stats?.totalDurationMs ?? messages.reduce((total, msg) => total + (Number(msg.durationMs) || 0), 0));
    summary.textContent = turns > 0
      ? '本会话 ' + turns.toLocaleString() + ' 轮回复' + (durationMs > 0 ? ' · ' + formatComposerElapsed(durationMs) : '')
      : '本会话暂无回复';
  }
}

function updateRunningUi() {
  for (const id of ['btnStop', 'runningIndicator', 'btnComposerStop', 'btnInterjectNow'])
    $(id).hidden = !state.isRunning;
  const send = $('btnSend');
  const shortcut = state.settings?.sendOnEnter ? 'Enter' : 'Ctrl+Enter';
  const tip = state.isRunning
    ? `排队发送 (${shortcut}) · 本步结束后自动插话；点 ⚡ 立即打断插话`
    : `发送消息 (${shortcut})`;
  send.classList.toggle('is-queue-mode', state.isRunning);
  send.removeAttribute('title');
  send.dataset.tip = tip;
  send.setAttribute('aria-label', tip);
  renderQueuedMessages();
  updateReplyIndicators();
  renderComposerMetrics();
}

function updateReplyIndicators() {
  const streamingMsgs = streamingAgents();
  if (state.isRunning && !composerRunStartedAt) {
    const starts = streamingMsgs.map(msg => Date.parse(msg.createdAt)).filter(Number.isFinite);
    composerRunStartedAt = starts.length ? Math.min(...starts) : Date.now();
  } else if (!state.isRunning) {
    composerRunStartedAt = 0;
  }
  renderComposerRunStatus(streamingMsgs);
  if (state.isRunning) ensureLiveElapsedTicker();
  $('groupActiveNames').textContent = state.isRunning ? streamingMsgs.map(m => m.senderName).join(' · ') : '';
  if (state.detail?.conversation?.kind !== 'group') return;
  for (const pill of $('groupBannerRoster').children) {
    const { rosterMemberId, rosterAgentId, rosterName } = pill.dataset;
    const active = state.isRunning && streamingMsgs.some(m => m.senderMemberId && rosterMemberId
      ? m.senderMemberId === rosterMemberId
      : (rosterName && m.senderName === rosterName) || (rosterAgentId && m.senderAgentId === rosterAgentId));
    pill.querySelector('.avatar-shell')?.classList.toggle('is-active', active);
  }
}

// ---- Right Dynamic Multi-Tab Workbench (p2 Overview + p3 New Tab Launcher) ----

const workbench = {
  tabs: [], // { id, kind, title, badge, badgeCls, rawPath?, fullPath?, inspectData?, viewMode?, imageZoom?, dirFilter?, startLine?, endLine? }
  activeTabId: null,
  overviewOpen: false,
  moreOpen: false,
  newTabSeq: 1,
  inlineSeq: 1,
  searchSeq: 0,
};

function getActiveWorkbenchTab() {
  if (!workbench.activeTabId) return null;
  return workbench.tabs.find((t) => t.id === workbench.activeTabId) || null;
}

function getActiveWorkbenchKind() {
  return getActiveWorkbenchTab()?.kind || null;
}

function closeWorkbenchPopovers() {
  let changed = false;
  if (workbench.overviewOpen) { workbench.overviewOpen = false; changed = true; }
  if (workbench.moreOpen) { workbench.moreOpen = false; changed = true; }
  if (changed) {
    if ($('wbOverviewPopover')) $('wbOverviewPopover').hidden = true;
    if ($('wbMorePopover')) $('wbMorePopover').hidden = true;
    $('btnWbOverview')?.classList.remove('open');
  }
}

function collectConversationArtifacts() {
  const seen = new Map();
  const pushArtifact = (rawTarget, explicitLabel) => {
    const raw = String(rawTarget || '').trim();
    if (!raw || /^https?:\/\//i.test(raw)) return;
    const { cleanTarget } = extractRefLineRange(raw);
    const decoded = decodeDisplayPath(cleanTarget);
    if (!decoded) return;
    const key = decoded.toLowerCase();
    if (seen.has(key)) return;
    const meta = getRefVisualMeta(decoded, false, /[\\/]$/.test(decoded));
    seen.set(key, {
      rawPath: cleanTarget,
      displayPath: decoded,
      label: explicitLabel || basename(decoded) || decoded,
      badgeText: meta.badgeText,
      badgeClass: meta.badgeClass,
      kind: meta.kind,
    });
  };

  for (const tab of workbench.tabs) {
    if (tab.kind === 'file' && !tab.isInlineSnippet && tab.inspectData?.kind !== 'directory') {
      pushArtifact(tab.fullPath || tab.rawPath, tab.title);
    }
  }

  const msgs = Array.isArray(state.detail?.messages) ? state.detail.messages : [];
  for (let i = msgs.length - 1; i >= 0; i--) {
    const m = msgs[i];
    const content = String(m?.content || '');
    const linkRe = /(^|[^!])\[([^\]\n]+)\]\(([^)\n]+)\)/g;
    let mm;
    while ((mm = linkRe.exec(content)) !== null) {
      const target = mm[3].trim();
      if (/^(file:\/\/\/?|[A-Za-z]:[\\/])/i.test(target) || /[\\/]/.test(target)) {
        pushArtifact(target, mm[2].trim());
      }
    }
    const tools = messageTools(m);
    for (const t of tools) {
      if (!t?.input || typeof t.input !== 'string') continue;
      try {
        const parsed = JSON.parse(t.input);
        for (const k of ['path', 'file_path', 'filePath', 'target_file', 'TargetFile']) {
          if (typeof parsed?.[k] === 'string') pushArtifact(parsed[k]);
        }
      } catch {}
    }
    if (seen.size >= 16) break;
  }

  return [...seen.values()].slice(0, 16);
}

function getWorkbenchToolDefs() {
  const isHome = !state.activeId && !state.draftRoom;
  const isDraft = !!state.draftRoom && !state.activeId;
  const isGroup = state.detail?.conversation?.kind === 'group' || state.draftRoom?.kind === 'group';
  const memberCount = isGroup ? (state.detail?.members?.length || state.draftRoom?.members?.length || 0) : 0;
  const ws = typeof currentWorkspacePath === 'function' ? currentWorkspacePath() : '';

  const tools = [];
  if (isGroup) {
    tools.push({ kind: 'members', icon: '👥', title: '成员管理', tabTitle: '成员', sub: `${memberCount} 位角色`, meta: String(memberCount) });
  }
  if (!isHome && !isDraft) {
    const taskCount = Array.isArray(state.detail?.tasks) ? state.detail.tasks.length : 0;
    tools.push({ kind: 'tasks', icon: '📋', title: '协同任务', tabTitle: '任务', sub: taskCount ? `${taskCount} 项记录` : '派发与进度', meta: taskCount ? String(taskCount) : '' });
  }
  tools.push({ kind: 'git', icon: '⑂', title: 'Git 审查', tabTitle: 'Git', sub: '变更与 Diff', meta: 'Diff' });
  tools.push({ kind: 'files', icon: '📁', title: '文件浏览', tabTitle: ws ? basename(ws) : '文件', sub: ws ? basename(ws) : '工作区目录', meta: '›' });
  tools.push({ kind: 'terminal', icon: '>_', title: '内置终端', tabTitle: '终端', sub: 'PowerShell', meta: 'PS' });
  tools.push({ kind: 'preview-dev', icon: '🌐', title: 'Dev 端口', tabTitle: 'Dev 预览', sub: '本机 Web 服务', meta: 'Web' });
  return tools;
}

function renderWorkbenchTabs() {
  const scroll = $('wbTabsScroll');
  if (!scroll) return;
  scroll.innerHTML = workbench.tabs.map((t) => {
    const active = t.id === workbench.activeTabId ? ' active' : '';
    const iconHtml = t.badgeCls
      ? `<span class="ref-badge ${escapeHtml(t.badgeCls)}">${escapeHtml(t.badge)}</span>`
      : `<span class="wb-tab-ico">${escapeHtml(t.badge || '•')}</span>`;
    return `<div class="wb-tab${active}" data-wb-tab="${escapeHtml(t.id)}" role="tab" aria-selected="${active ? 'true' : 'false'}" title="${escapeHtml(t.fullPath || t.title)}">` +
      iconHtml +
      `<span class="wb-tab-title">${escapeHtml(t.title)}</span>` +
      `<button type="button" class="wb-tab-close" data-wb-close="${escapeHtml(t.id)}" title="关闭标签页">×</button>` +
      `</div>`;
  }).join('');

  const activeEl = scroll.querySelector('.wb-tab.active');
  if (activeEl) {
    requestAnimationFrame(() => activeEl.scrollIntoView({ inline: 'nearest', block: 'nearest' }));
  }

  $('btnWbOverview')?.classList.toggle('open', workbench.overviewOpen);
  const isCollapsed = $('appShell')?.classList.contains('drawer-collapsed');
  $('btnToggleWorkbench')?.classList.toggle('active', !isCollapsed);
}

function renderWorkbenchOverview() {
  const pop = $('wbOverviewPopover');
  if (!pop) return;
  pop.hidden = !workbench.overviewOpen;
  if (!workbench.overviewOpen) return;

  const tools = getWorkbenchToolDefs();
  const isGroup = state.detail?.conversation?.kind === 'group' || state.draftRoom?.kind === 'group';
  const members = isGroup ? (state.detail?.members || state.draftRoom?.members || []) : [];
  const artifacts = collectConversationArtifacts();

  const toolsHtml = `<div class="ov-section-head"><span>概览</span><span style="opacity:.65">工作台</span></div>` +
    tools.map((t) => `<button type="button" class="ov-item" data-ov-tool="${escapeHtml(t.kind)}">` +
      `<span class="ov-item-left"><span>${escapeHtml(t.icon)}</span><span class="ov-item-label">${escapeHtml(t.title)}</span></span>` +
      (t.meta ? `<span class="ov-item-meta">${escapeHtml(t.meta)}</span>` : '') +
      `</button>`).join('');

  const membersHtml = members.length
    ? `<div class="ov-sep"></div><div class="ov-section-head"><span>群聊角色</span><span class="ov-count">${members.length}</span></div>` +
      members.map((m) => {
        const name = m.displayName || m.agentName || '成员';
        const handle = m.memberHandle || m.handle ? `@${m.memberHandle || m.handle}` : '';
        const mdl = m.modelOverride ? shortModelLabel(m.modelOverride) : '';
        return `<button type="button" class="ov-item" data-ov-tool="members">` +
          `<span class="ov-item-left"><span>${m.isModerator ? '★' : '◎'}</span><span class="ov-item-label">${escapeHtml(name)} ${escapeHtml(handle)}</span></span>` +
          (mdl ? `<span class="ov-item-meta">${escapeHtml(mdl)}</span>` : '') +
          `</button>`;
      }).join('')
    : '';

  const artifactsHtml = artifacts.length
    ? `<div class="ov-sep"></div><div class="ov-section-head"><span>本会话产物</span><span class="ov-count">${artifacts.length}</span></div>` +
      artifacts.map((a) => `<button type="button" class="ov-item" data-ov-file="${escapeHtml(a.rawPath)}" title="${escapeHtml(a.displayPath)}">` +
        `<span class="ov-item-left"><span class="ref-badge ${escapeHtml(a.badgeClass)}">${escapeHtml(a.badgeText)}</span><span class="ov-item-label">${escapeHtml(a.label)}</span></span>` +
        `</button>`).join('')
    : '';

  pop.innerHTML = toolsHtml + membersHtml + artifactsHtml;
}

function renderWorkbenchMoreMenu() {
  const pop = $('wbMorePopover');
  if (!pop) return;
  pop.hidden = !workbench.moreOpen;
  if (!workbench.moreOpen) return;
  const hasMultiple = workbench.tabs.length > 1;
  const hasFiles = workbench.tabs.some((t) => t.kind === 'file');
  pop.innerHTML =
    `<button type="button" class="ov-item" data-wb-more="close-others"${hasMultiple ? '' : ' disabled'}><span>✕ 关闭其他标签页</span></button>` +
    `<button type="button" class="ov-item" data-wb-more="close-files"${hasFiles ? '' : ' disabled'}><span>🗂️ 关闭全部文件标签</span></button>` +
    `<div class="ov-sep"></div>` +
    `<button type="button" class="ov-item" data-wb-more="reset-width"><span>↺ 恢复右侧默认宽度</span></button>`;
}

function renderNewTabLauncher() {
  const grid = $('wbNewTabGrid');
  if (!grid) return;
  const tools = getWorkbenchToolDefs();
  grid.innerHTML = tools.map((t) =>
    `<button type="button" class="bento-card" data-nt-tool="${escapeHtml(t.kind)}">` +
      `<span class="bento-icon">${escapeHtml(t.icon)}</span>` +
      `<div><div class="bento-title">${escapeHtml(t.title)}</div><div class="bento-sub">${escapeHtml(t.sub)}</div></div>` +
    `</button>`
  ).join('');

  const artifacts = collectConversationArtifacts();
  const wrap = $('wbNewTabArtifactsWrap');
  const row = $('wbNewTabArtifacts');
  if (wrap && row) {
    wrap.hidden = artifacts.length === 0;
    row.innerHTML = artifacts.map((a) =>
      `<button type="button" class="ref-pill" data-nt-file="${escapeHtml(a.rawPath)}" title="${escapeHtml(a.displayPath)}">` +
        `<span class="ref-badge ${escapeHtml(a.badgeClass)}">${escapeHtml(a.badgeText)}</span>` +
        `<span class="ref-name">${escapeHtml(a.label)}</span>` +
      `</button>`
    ).join('');
  }
}

function activateWorkbenchTab(tabId, { ensureOpen = true } = {}) {
  const tab = workbench.tabs.find((t) => t.id === tabId);
  if (!tab) return;
  workbench.activeTabId = tab.id;
  closeWorkbenchPopovers();

  const shell = $('appShell');
  if (ensureOpen && shell) {
    shell.classList.remove('drawer-collapsed');
    const inGroup = state.detail?.conversation?.kind === 'group' || state.draftRoom?.kind === 'group';
    if (inGroup && tab.kind === 'members') state.userCollapsedDrawerInGroup = false;
  }

  document.querySelectorAll('.drawer-pane').forEach((p) => p.classList.remove('active'));

  if (tab.kind === 'members') {
    $('tabMembers')?.classList.add('active');
    markActivePreviewPill('');
  } else if (tab.kind === 'tasks') {
    $('tabTasks')?.classList.add('active');
    markActivePreviewPill('');
  } else if (tab.kind === 'git') {
    $('tabGit')?.classList.add('active');
    markActivePreviewPill('');
    loadGitDiff();
  } else if (tab.kind === 'terminal') {
    $('tabTerminal')?.classList.add('active');
    markActivePreviewPill('');
  } else if (tab.kind === 'preview-dev') {
    $('tabPreview')?.classList.add('active');
    closeFilePreviewMode();
    loadDevPorts();
  } else if (tab.kind === 'newtab') {
    $('tabNewLauncher')?.classList.add('active');
    markActivePreviewPill('');
    renderNewTabLauncher();
    requestAnimationFrame(() => $('wbNewTabSearch')?.focus());
  } else if (tab.kind === 'file') {
    $('tabPreview').classList.add('active', 'is-file-preview');
    $('previewFrame').hidden = true;
    $('previewEmptyHint').hidden = true;
    $('previewFileHeader').hidden = !tab.inspectData;
    $('previewFileViewport').hidden = false;
    previewState.activeKind = 'local';
    previewState.currentData = tab.inspectData;
    previewState.currentPath = tab.fullPath || tab.rawPath || '';
    markActivePreviewPill(previewState.currentPath);
    if (tab.inspectData) {
      previewState.viewMode = tab.viewMode || 'rendered';
      previewState.imageZoom = tab.imageZoom || 'fit';
      previewState.dirFilter = tab.dirFilter || '';
      renderLocalPreviewHeader();
      renderLocalPreviewBody();
    } else {
      const status = document.createElement('div');
      status.className = 'preview-status-card';
      status.textContent = tab.previewError || '正在查找文件…';
      $('previewFileViewport').replaceChildren(status);
    }
  }

  renderWorkbenchTabs();
  syncDrawerButtons(tab.kind);
}

function addWorkbenchTab(tab) {
  const active = getActiveWorkbenchTab();
  if (active?.kind === 'newtab') workbench.tabs[workbench.tabs.indexOf(active)] = tab;
  else workbench.tabs.push(tab);
  return tab;
}

function openWorkbenchTool(kind, { allowToggle = false } = {}) {
  const norm = kind === 'preview' ? 'preview-dev' : kind;
  if (norm === 'files') {
    const ws = (typeof currentWorkspacePath === 'function' ? currentWorkspacePath() : '') || state.settings?.defaultWorkspace || '';
    if (!ws) {
      showToast('当前未选择工作目录', 'error');
      return;
    }
    openPathPreview(ws);
    return;
  }

  const shell = $('appShell');
  const isOpen = shell && !shell.classList.contains('drawer-collapsed');
  if (allowToggle && isOpen && getActiveWorkbenchKind() === norm) {
    shell.classList.add('drawer-collapsed');
    syncDrawerButtons(null);
    const inGroup = state.detail?.conversation?.kind === 'group' || state.draftRoom?.kind === 'group';
    if (inGroup) state.userCollapsedDrawerInGroup = true;
    renderWorkbenchTabs();
    return;
  }

  const existing = workbench.tabs.find((t) => t.kind === norm);
  if (existing) {
    activateWorkbenchTab(existing.id, { ensureOpen: true });
    return;
  }

  const meta = {
    members: { title: '成员', badge: '👥' },
    tasks: { title: '任务', badge: '📋' },
    git: { title: 'Git 审查', badge: '⑂' },
    terminal: { title: '终端', badge: '>_' },
    'preview-dev': { title: 'Dev 预览', badge: '🌐' },
  }[norm] || { title: '成员', badge: '👥' };

  const tab = addWorkbenchTab({ id: `tool:${norm}`, kind: norm, ...meta, badgeCls: '' });
  activateWorkbenchTab(tab.id);
}

function openWorkbenchNewTab() {
  const existingEmpty = workbench.tabs.find((t) => t.kind === 'newtab');
  if (existingEmpty) {
    activateWorkbenchTab(existingEmpty.id, { ensureOpen: true });
    return;
  }
  const tab = addWorkbenchTab({ id: `newtab:${workbench.newTabSeq++}`, kind: 'newtab', title: '新标签页', badge: '+', badgeCls: '' });
  activateWorkbenchTab(tab.id);
}

function closeWorkbenchTab(tabId) {
  const idx = workbench.tabs.findIndex((t) => t.id === tabId);
  if (idx < 0) return;
  workbench.tabs.splice(idx, 1);
  if (workbench.tabs.length === 0) {
    openWorkbenchNewTab();
    return;
  }
  if (workbench.activeTabId === tabId) {
    const next = workbench.tabs[Math.min(idx, workbench.tabs.length - 1)];
    activateWorkbenchTab(next.id, { ensureOpen: false });
  } else {
    renderWorkbenchTabs();
  }
}

function openDrawerTab(tabName, allowToggle = true) {
  openWorkbenchTool(tabName, { allowToggle });
}

function syncDrawerButtons(activeTab) {
  const collapsed = $('appShell')?.classList.contains('drawer-collapsed');
  $('btnToggleWorkbench')?.classList.toggle('active', !collapsed && !!activeTab);
}

function selectOptionHtml(value, label, selected = false) {
  return `<option value="${escapeHtml(value)}"${selected ? ' selected' : ''}>${escapeHtml(label)}</option>`;
}

function buildAgentModelOptionsHtml(a, currentModel, includeCustomOpt = true, emptyPrefix = null) {
  const avail = Array.isArray(a?.availableModels) ? a.availableModels : [];
  const compatProviders = (a && !isModelProvider(a)) ? getCompatibleProvidersForAgent(a) : [];
  let defaultLabel;
  if (emptyPrefix) {
    const fallback = modelDisplayName(a?.defaultModel || a?.cliDefaultModel, a);
    defaultLabel = fallback ? `${emptyPrefix} (${fallback})` : emptyPrefix;
  } else {
    defaultLabel = a?.cliDefaultModel ? `跟随 CLI 默认 (${modelDisplayName(a.cliDefaultModel, a)})` : '跟随 CLI 默认';
  }
  const cur = String(currentModel || '').trim();
  const curLower = cur.toLowerCase();
  const modelIdOf = (m) => typeof m === 'string' ? m : String(m?.id || '');
  const allRoutes = new Set(avail.map((m) => modelIdOf(m).toLowerCase()));
  let providerHtml = '';
  for (const p of compatProviders) {
    const pModels = getProviderModelIds(p);
    if (!pModels.length) continue;
    const optsHtml = pModels.map((m) => {
      const route = encodeProviderModelRoute(p.id, m.id);
      const key = route.toLowerCase();
      allRoutes.add(key);
      return selectOptionHtml(route, m.label || m.id, !!cur && key === curLower);
    }).join('');
    const label = escapeHtml(`提供方 · ${p.name} (${providerProtocolLabel(p.protocol)})`);
    providerHtml += `<optgroup label="${label}">${optsHtml}</optgroup>`;
  }
  const inList = !cur || allRoutes.has(curLower);

  let html = selectOptionHtml('', defaultLabel, !cur);
  const nativeOptionsHtml = avail.map((m) => {
    const id = modelIdOf(m);
    const disp = typeof m === 'string' ? m : (m.label && m.label !== id ? m.label : id);
    const tag = m?.isCliDefault ? ' ★ 默认' : '';
    return selectOptionHtml(id, `${disp}${tag}`, !!cur && id.toLowerCase() === curLower);
  }).join('');
  html += providerHtml && avail.length
    ? `<optgroup label="本地 CLI 原生模型">${nativeOptionsHtml}</optgroup>`
    : nativeOptionsHtml;
  html += providerHtml;
  if (cur && !inList && !includeCustomOpt) {
    html += selectOptionHtml(cur, `${modelDisplayName(cur, a)} (自定义)`, true);
  }
  if (includeCustomOpt) {
    html += selectOptionHtml('__custom__', '✎ 手动输入自定义模型 ID…', !!cur && !inList);
  }
  return { html, isCustomSelected: !!(cur && !inList) };
}

const pendingMemberFields = new Map();
const memberFocusBoundLists = new WeakSet();
let restoringMemberFields = false;

function memberTextField(input) {
  const isName = input.hasAttribute('data-name-member');
  return { id: isName ? input.dataset.nameMember : input.dataset.roleMember, field: isName ? 'name' : 'role' };
}

function memberFieldKey(input, roomId = state.activeId) {
  const { id, field } = memberTextField(input);
  return `${roomId}:${id}:${field}`;
}

function buildAgentSelectOptionsHtml(selectedId, usable, withHandle = false, fallbackName = selectedId) {
  const selectedAgent = state.agents.find((a) => a.id === selectedId) || null;
  const unavailReason = (selectedAgent && isModelProvider(selectedAgent)) ? '仅作模型提供方，请改选本地 CLI' : '不可用，请改选';
  const unavailableOpt = selectedId && !usable.some((a) => a.id === selectedId)
    ? `<option value="${escapeHtml(selectedId)}" selected disabled>${escapeHtml(formatAgentOptionLabel(selectedAgent || { name: fallbackName }))} (${unavailReason})</option>`
    : '';
  const options = usable.map((a) => {
    const label = withHandle ? `${escapeHtml(a.name)} (@${escapeHtml(a.handle)})` : escapeHtml(formatAgentOptionLabel(a));
    return `<option value="${escapeHtml(a.id)}" ${a.id === selectedId ? 'selected' : ''}>${label}</option>`;
  }).join('');
  return unavailableOpt + options;
}

function memberCardHeadHtml(m) {
  const { effName, effHandle, avatar: memberAvHtml } = memberDisplay(m, 20);
  const viaCli = m.displayName && m.displayName !== m.agentName
    ? `<span style="color:var(--text-muted);font-size:11px;">(${escapeHtml(m.agentName)})</span>`
    : '';
  const authWarn = m.agentAuthStatus === 'logged_out'
    ? `<span class="auth-badge logged-out" style="margin-left:4px;">未登录</span>`
    : '';
  return `<span style="display:flex;align-items:center;gap:6px;flex-wrap:wrap;">${memberAvHtml}${escapeHtml(effName)} ${viaCli}<span style="color:var(--text-muted);font-weight:400">@${escapeHtml(effHandle)}</span>${authWarn}</span>` +
    `<span>${m.isModerator ? '★ 主持人' : ''}</span>`;
}

function buildMemberCardHtml(m, idx, isDraft, usable, canRemoveMember, removeTitle) {
  const agent = state.agents.find((a) => a.id === m.agentId);
  const { html: modelOpts } = buildAgentModelOptionsHtml(agent, m.modelOverride || '', false, '跟随全局默认');
  const effHandle = memberHandle(m);
  const id = m.id;
  const value = isDraft ? idx : id;
  const field = (draftAttr, savedAttr) => `${isDraft ? draftAttr : savedAttr}="${escapeHtml(value)}"`;
  const fields = {
    name: field('data-draft-name-idx', 'data-name-member'),
    handle: field('data-draft-handle-idx', 'data-handle-member'),
    agent: field('data-draft-agent-idx', 'data-member-agent-id'),
    role: field('data-draft-role-idx', 'data-role-member'),
    model: field('data-draft-model-idx', 'data-member-model-id'),
    mod: field('data-draft-mod-idx', 'data-set-mod'),
    del: field('data-draft-del-idx', 'data-remove-member')
  };
  const modButton = `<button class="btn btn-ghost btn-xs" ${fields.mod} type="button">${m.isModerator ? '已是主持人' : '设为主持人'}</button>` +
    (isDraft ? '' : `<button class="btn btn-ghost btn-xs" data-reset-sess="${escapeHtml(id)}" type="button" title="清空该成员的 CLI 会话记忆">重置上下文</button>`);

  return `<div class="member-card"${isDraft ? '' : ` data-member-id="${escapeHtml(id)}"`}>` +
    `<div class="member-card-head">${memberCardHeadHtml(m)}</div>` +
    `<div class="member-edit-row">` +
      `<input class="input-compact" ${fields.name} value="${escapeHtml(m.displayName || '')}" placeholder="角色名（可选）" title="成员角色显示名" />` +
      `<input class="input-compact" ${fields.handle} value="${escapeHtml(effHandle)}" placeholder="@别名" title="成员 @ 提及别名" />` +
    `</div>` +
    `<div class="member-agent-wrap"><select class="select-full member-agent-select" ${fields.agent} title="${isDraft ? '切换此角色绑定的智能体 CLI' : '更换底层智能体 CLI（自动继承上下文）'}">${buildAgentSelectOptionsHtml(m.agentId, usable, false, m.agentName || m.agentId)}</select></div>` +
    `<input class="input-compact member-role-input" ${fields.role} value="${escapeHtml(isDraft ? (m.rolePrompt || '') : m.rolePrompt)}" placeholder="${isDraft ? '职责设定…' : '职责设定（如：只负责审查并发安全）'}" />` +
    (agent ? `<div class="member-model-wrap"><select class="select-full member-model-select" ${fields.model} title="${isDraft ? '调整此角色的模型' : '仅为当前会话切换此角色使用的模型'}">${modelOpts}</select></div>` : '') +
    `<div class="rc-desc member-capabilities">${escapeHtml(agentCapabilities(agent))}</div>` +
    `<div class="member-card-actions">` +
      (isDraft ? modButton : `<div style="display:flex;gap:6px;">${modButton}</div>`) +
      `<button class="btn btn-danger btn-xs" ${fields.del} ${canRemoveMember ? '' : 'disabled'} title="${removeTitle}" type="button">移除</button>` +
    `</div>` +
  `</div>`;
}

function renderMembersPaneFromList(members, isDraft = false) {
  restoringMemberFields = true;
  const list = Array.isArray(members) ? members : [];
  const focused = document.activeElement;
  const focusState = focused?.matches?.('[data-name-member], [data-role-member]')
    ? { key: memberFieldKey(focused), start: focused.selectionStart,
      end: focused.selectionEnd, direction: focused.selectionDirection }
    : null;
  const addBox = document.querySelector('#tabMembers .drawer-add-box');
  if (addBox) addBox.hidden = isDraft && state.draftRoom?.kind !== 'group';
  const usable = getExecutableAgents();
  const canRemoveMember = list.length > 1;
  const removeTitle = canRemoveMember ? '移除此角色' : '至少保留 1 位角色';

  $('memberList').innerHTML = list.length
    ? list.map((m, idx) => buildMemberCardHtml(m, idx, isDraft, usable, canRemoveMember, removeTitle)).join('')
    : emptyStateHtml('暂无成员，可在下方添加。', 'padding:8px 4px;');
  try {
    initCustomSelects();
    const fieldInputs = new Map([...$('memberList').querySelectorAll('[data-name-member], [data-role-member]')]
      .map((input) => [memberFieldKey(input), input]));
    for (const [key, edit] of pendingMemberFields) {
      if (!key.startsWith(`${state.activeId}:`)) continue;
      const input = fieldInputs.get(key);
      if (!input) continue;
      if (input.value === edit.value) { pendingMemberFields.delete(key); continue; }
      input.value = edit.value;
    }
    const input = focusState ? fieldInputs.get(focusState.key) : null;
    if (input) {
      input.focus({ preventScroll: true });
      input.setSelectionRange(focusState.start, focusState.end, focusState.direction);
    }
  } finally { restoringMemberFields = false; }
}

function renderMembersPane() {
  const d = state.detail;
  if (!d) {
    renderMembersPaneFromList(state.draftRoom?.members || [], !!state.draftRoom);
    return;
  }
  renderMembersPaneFromList(d.members, false);
  if (d.conversation.kind === 'group') renderGroupRoomChrome(d.conversation, d.members);
}

function refreshMemberSummaryViews(room, members, memberId = null) {
  if (!room) return;
  const isGroup = room.kind === 'group';
  if (isGroup) {
    renderGroupRoomChrome(room, members);
    const welcomeRoles = document.querySelector('#timeline .group-welcome-roles');
    if (welcomeRoles) welcomeRoles.innerHTML = buildGroupWelcomeRolesHtml(members);
  }
  renderMentionChipsFromList(members, isGroup);
  if (memberId) {
    const member = members.find((m) => m.id === memberId);
    const head = $('memberList').querySelector(`[data-member-id="${CSS.escape(memberId)}"] .member-card-head`);
    if (member && head) head.innerHTML = memberCardHeadHtml(member);
  }
}

function updateDraftMemberName(input) {
  const m = state.draftRoom?.members?.[Number(input.dataset.draftNameIdx)];
  if (!m) return;
  m.displayName = input.value.trim();
  m.effectiveName = m.displayName || m.agentName;
  state.draftRoom.customized = true;
  const head = input.closest('.member-card')?.querySelector('.member-card-head');
  if (head) head.innerHTML = memberCardHeadHtml(m);
}

function updateDraftRolePrompt(input) {
  const m = state.draftRoom?.members?.[Number(input.dataset.draftRoleIdx)];
  if (!m) return;
  m.rolePrompt = input.value;
  state.draftRoom.customized = true;
}

function renderTasksPane() {
  const d = state.detail;
  if (!d) return;
  const dependencies = $('taskDependencies');
  const selected = new Set([...dependencies.querySelectorAll(':checked')].map(input => input.value));
  const allTasks = Array.isArray(d.tasks) ? d.tasks : [];
  const tasks = allTasks.filter(t => t.parentAgentId !== 'arena');
  $('taskPrerequisites').hidden = !tasks.length;
  dependencies.innerHTML = tasks.map(t => `<label class="checkbox-row"><input type="checkbox" value="${escapeHtml(t.id)}" ${selected.has(t.id) ? 'checked' : ''}>${escapeHtml(t.title)}</label>`).join('');
  if (allTasks.length === 0) {
    $('taskList').innerHTML = emptyStateHtml('暂无子任务记录。Agent 回复中输出 <<<DELEGATE>>> 或在此手动派发。', 'font-size:12px;color:var(--text-muted)');
    return;
  }
  const groups = ['待执行','进行中','需处理','待验收','已完成'];
  const titles = new Map(tasks.map(t => [t.id, t.title]));
  const stages = new Map([['queued', 0], ['running', 1]]);
  const cards = groups.map(() => []);
  const card = (t, stage) =>
    `<div class="task-card">` +
      `<div class="task-card-head">` +
        `<span>${escapeHtml(t.title)}</span>` +
        `<span class="branch-badge">${escapeHtml(t.status)}</span>` +
      `</div>` +
      `<div style="font-size:12px;color:var(--text-muted);margin-top:4px;">执行者: ${escapeHtml(t.targetAgentName)}${t.branchName ? ` · 分支 ${escapeHtml(t.branchName)}` : ''}</div>` +
      (t.dependencies?.length ? `<div class="rc-desc">依赖 ${escapeHtml(t.dependencies.map(id => titles.get(id) || '已移除').join('、'))}</div>` : '') +
      (t.resultSummary ? `<details><summary>执行结果</summary>${escapeHtml(t.resultSummary)}</details>` : '') +
      (t.previousResult ? `<details><summary>上次结果</summary>${escapeHtml(t.previousResult)}</details>` : '') +
      `<div style="display:flex;gap:8px;margin-top:6px;">` +
        (t.childConversationId ? `<button class="btn btn-ghost btn-xs" data-jump-conv="${escapeHtml(t.childConversationId)}" type="button">查看子线程</button>` : '') +
        (stage < 2 ? `<button class="btn btn-danger btn-xs" data-cancel-task="${escapeHtml(t.id)}" type="button">取消</button>` : '') +
        (t.parentAgentId !== 'arena' && [2,3].includes(stage) ? `<button class="btn btn-primary btn-xs" data-${stage === 3 ? 'accept-task' : 'step'}="${escapeHtml(t.id)}" type="button">${stage === 3 ? '验收通过' : '重试此步'}</button>` : '') +
      `</div>` +
    `</div>`;
  for (const task of allTasks) {
    const stage = task.status === 'completed'
      ? (task.accepted || task.parentAgentId === 'arena' ? 4 : 3)
      : stages.get(task.status) ?? 2;
    cards[stage].push(card(task, stage));
  }
  $('taskList').innerHTML = cards.map((rows, i) =>
    `<section><div class="section-header">${groups[i]} · ${rows.length}</div>${rows.join('')}</section>`
  ).join('');
}

async function loadGitDiff() {
  return review.load();
}

// ---- Terminal Tab ----

function getTerminalSession() {
  const key = state.activeId || '';
  if (!state.terminalSessions.has(key)) {
    state.terminalSessions.set(key, { runId: null, output: '在当前会话工作目录运行命令…', input: '' });
  }
  return state.terminalSessions.get(key);
}

function renderTerminalSession() {
  const session = getTerminalSession();
  $('termCmdInput').value = session.input;
  $('termOutputBox').textContent = session.output;
  $('btnTermRun').disabled = !!session.runId;
  $('btnTermKill').hidden = !session.runId;
}

async function runTerminalCommand(cmd) {
  const clean = (cmd ?? $('termCmdInput').value).trim();
  const session = getTerminalSession();
  if (!clean || session.runId) return;
  if (state.termHistory[state.termHistory.length - 1] !== clean) {
    state.termHistory.push(clean);
  }
  state.termHistIdx = state.termHistory.length;
  $('termCmdInput').value = clean;
  const conversationId = state.activeId;
  const cwd = currentWorkspacePath();
  session.input = clean;
  session.output = `$ ${clean}  (cwd: ${cwd})\n执行中…`;
  const runId = crypto.randomUUID();
  session.runId = runId;
  renderTerminalSession();

  try {
    const res = await postJson('/api/terminal/exec', {
      runId,
      conversationId,
      workingDirectory: cwd,
      command: clean
    });
    session.output = `$ ${clean}  (cwd: ${res.workingDirectory}, exit=${res.exitCode})\n\n${res.output || '(无输出)'}`;
  } catch (err) {
    session.output = `$ ${clean}\n${err.message}`;
  } finally {
    if (session.runId === runId) session.runId = null;
    renderTerminalSession();
  }
}

// ---- @ Mention (Agents + Files) & / Slash Command Popups ----

function closeComposerPopup(popup, menu) {
  menu.search?.abort();
  menu.search = null;
  menu.open = false;
  popup.hidden = true;
}
const shortcutRanges = new WeakMap();

function shortcutCommand(textarea) {
  const draft = composerDraft();
  const range = shortcutRanges.get(draft);
  if (!range) return null;
  const { prefix, separator, suffix } = range;
  const end = textarea.value.length - suffix.length;
  const command = textarea.value.slice(prefix.length + separator.length, end);
  if (textarea.value.startsWith(prefix + separator) && textarea.value.endsWith(suffix) && /^\/[^\r\n]*$/.test(command)) {
    return { start: prefix.length, end, command };
  }
  shortcutRanges.delete(draft);
  return null;
}

async function updateComposerPopup(textarea, popup, mState) {
  closeComposerPopup(popup, mState);
  const pos = textarea.selectionStart;
  const before = textarea.value.slice(0, pos);
  const show = (startIndex, items) => {
    if (!items.length) return;
    Object.assign(mState, { startIndex, items, open: true, mode: items[0].kind, activeIdx: 0 });
    renderComposerPopup(popup, mState);
  };

  // Check "/model <query>" model autocomplete from discovered CLI models
  const modelMatch = before.match(/(?:^|\n)\/model\s+([a-zA-Z0-9_.\-:\/\[\]]*)$/);
  if (modelMatch) {
    const mq = modelMatch[1].toLowerCase();
    const targetMembers = state.detail?.members || state.draftRoom?.members || null;
    const targetAgents = targetMembers
      ? targetMembers.map((m) => state.agents.find((a) => a.id === m.agentId)).filter((a) => a && !isModelProvider(a))
      : getExecutableAgents();
    const seenM = new Set();
    const modelItems = [];
    for (const ag of targetAgents) {
      for (const m of ag.availableModels || []) {
        if (!m?.id || seenM.has(m.id)) continue;
        if (mq && !m.id.toLowerCase().includes(mq) && !(m.label || '').toLowerCase().includes(mq)) continue;
        seenM.add(m.id);
        modelItems.push({
          kind: 'slash',
          cmd: `/model ${m.id}`,
          desc: `${ag.name}${m.isCliDefault ? ' ★ CLI默认' : ''}`,
          cmdKind: 'server'
        });
        if (modelItems.length >= 25) break;
      }
      if (modelItems.length >= 25) break;
      for (const p of getCompatibleProvidersForAgent(ag)) {
        for (const pm of getProviderModelIds(p)) {
          const route = encodeProviderModelRoute(p.id, pm.id);
          if (seenM.has(route)) continue;
          if (mq && !pm.id.toLowerCase().includes(mq) && !p.name.toLowerCase().includes(mq)) continue;
          seenM.add(route);
          modelItems.push({
            kind: 'slash',
            cmd: `/model ${route}`,
            desc: `${ag.name} · 提供方 ${p.name}`,
            cmdKind: 'server'
          });
          if (modelItems.length >= 25) break;
        }
        if (modelItems.length >= 25) break;
      }
      if (modelItems.length >= 25) break;
    }
    return show(pos - modelMatch[0].replace(/^\n/, '').length, modelItems);
  }

  // Check "/" slash commands at start of text or line
  const slashMatch = before.match(/(?:^|\n)(\/[a-zA-Z0-9_-]*)$/);
  if (slashMatch) {
    const q = slashMatch[1].toLowerCase();
    const items = SLASH_COMMANDS.filter(c => c.cmd.toLowerCase().startsWith(q))
      .map(c => ({ kind: 'slash', cmd: c.cmd, desc: c.desc, cmdKind: c.kind }));
    return show(pos - q.length, items);
  }

  // Check "@" mention (agents + project files)
  const atMatch = before.match(/(?:^|[\s(（])@([a-zA-Z0-9_\-./\\\u4e00-\u9fa5]*)$/);
  if (!atMatch) return;
  const query = atMatch[1].toLowerCase();
  const start = pos - atMatch[1].length - 1;
  const members = state.detail?.members || state.draftRoom?.members;
  const agents = members
    ? members.map(m => ({ handle: memberHandle(m), label: memberName(m), color: m.agentColor }))
    : getExecutableAgents().map(a => ({ handle: a.handle, label: a.name, color: a.color }));
  if (!members || (state.detail?.conversation || state.draftRoom)?.kind === 'group') {
    agents.push({ handle: 'all', label: '全体成员', color: '#6366F1' });
  }
  const items = agents.filter(a => a.handle.toLowerCase().includes(query) || a.label.toLowerCase().includes(query))
    .map(a => ({ kind: 'agent', ...a }));
  show(start, items);

  const ws = currentWorkspacePath();
  if (!ws) return;
  const search = mState.search = new AbortController();
  try {
    const files = await api(`/api/workspace/files?workspacePath=${encodeURIComponent(ws)}&q=${encodeURIComponent(query)}&limit=10`,
      { signal: search.signal, silent: true });
    if (search.signal.aborted || currentWorkspacePath() !== ws || textarea.selectionStart !== pos ||
        textarea.value.slice(0, pos) !== before || !files.length) return;
    items.push(...files.map(f => ({ kind: 'file', path: f.relativePath, isDir: f.isDirectory })));
    if (mState.open) renderComposerPopup(popup, mState);
    else show(start, items);
  } catch {
    // Local mentions are still available when the workspace is offline.
  } finally {
    if (mState.search === search) mState.search = null;
  }
}

function renderComposerPopup(popup, mState) {
  popup.hidden = false;
  if (mState.mode === 'slash') {
    popup.innerHTML = `<div class="popup-section-label">斜杠命令</div>` + mState.items.map((item, idx) =>
      `<div class="mention-opt ${idx === mState.activeIdx ? 'active' : ''}" data-mention-idx="${idx}">` +
        `<span style="font-family:var(--font-mono);color:#a5b4fc;">${escapeHtml(item.cmd)}</span>` +
        `<span style="font-size:11px;color:var(--text-muted)">${escapeHtml(item.desc)}</span>` +
      `</div>`
    ).join('');
    return;
  }

  let html = '';
  let sawAgentHeader = false;
  let sawFileHeader = false;
  mState.items.forEach((item, idx) => {
    if (item.kind === 'agent' && !sawAgentHeader) {
      html += `<div class="popup-section-label">智能体</div>`;
      sawAgentHeader = true;
    } else if (item.kind === 'file' && !sawFileHeader) {
      html += `<div class="popup-section-label">项目文件 / 目录</div>`;
      sawFileHeader = true;
    }
    if (item.kind === 'agent') {
      html += `<div class="mention-opt ${idx === mState.activeIdx ? 'active' : ''}" data-mention-idx="${idx}">` +
        `<span style="display:flex;align-items:center;gap:6px;"><span class="mini-dot" style="background:${escapeHtml(item.color)}"></span>@${escapeHtml(item.handle)}</span>` +
        `<span style="font-size:11.5px;color:var(--text-muted)">${escapeHtml(item.label)}</span>` +
      `</div>`;
    } else {
      html += `<div class="mention-opt ${idx === mState.activeIdx ? 'active' : ''}" data-mention-idx="${idx}">` +
        `<span style="font-family:var(--font-mono);font-size:12px;">${item.isDir ? '📁' : '📄'} ${escapeHtml(item.path)}</span>` +
        `<span style="font-size:11px;color:var(--text-muted)">引用</span>` +
      `</div>`;
    }
  });
  popup.innerHTML = html;
}

async function applyPopupChoice(textarea, popup, mState, idx) {
  const choice = mState.items[idx];
  if (!choice) return;
  const end = textarea.selectionStart;
  closeComposerPopup(popup, mState);

  if (choice.kind === 'slash') {
    if (choice.cmdKind === 'fill') {
      textarea.setRangeText(choice.cmd, mState.startIndex, end, 'end');
      saveEditedComposer(textarea);
      textarea.focus();
      return;
    }
    const draft = composerDraft();
    const before = textarea.value;
    const shortcut = shortcutCommand(textarea);
    const start = shortcut?.start ?? mState.startIndex;
    const ok = await handleSlashUiOrServer(choice.cmd);
    if (ok !== false && composerDraft() === draft && textarea.value === before) {
      textarea.setRangeText('', start, shortcut?.end ?? end, 'end');
      shortcutRanges.delete(draft);
      saveEditedComposer(textarea);
    }
    return;
  }

  if (choice.kind === 'agent') {
    const insert = `@${choice.handle} `;
    textarea.setRangeText(insert, mState.startIndex, end, 'end');
    saveEditedComposer(textarea);
    textarea.focus();
    return;
  }

  // Project file selection: remove "@query", add to pendingFiles strip cleanly
  textarea.value = textarea.value.slice(0, mState.startIndex) + textarea.value.slice(end);
  if (!state.pendingFiles.includes(choice.path)) {
    state.pendingFiles.push(choice.path);
    renderAttachmentStrips();
    workspace.persist();
  } else saveEditedComposer(textarea);
  textarea.focus();
}

async function handleSlashUiOrServer(cmd) {
  const trimmed = cmd.trim();
  if (trimmed === '/teams') { openTeamsModal(); return; }
  if (trimmed === '/arena') { openArenaModal(); return; }
  if (trimmed === '/diff') { openDrawerTab('git'); return; }
  if (trimmed === '/terminal') { openDrawerTab('terminal'); return; }
  if (trimmed === '/preview') { openDrawerTab('preview'); return; }
  if (trimmed === '/rules') { openRulesModal(); return; }
  if (trimmed === '/prompts') { openPromptsModal(); return; }
  if (trimmed === '/worktrees') { openWorktreesModal(); return; }
  if (trimmed === '/search') { openSearchModal(); return; }
  if (trimmed === '/export') { exportActiveConversationMarkdown(); return; }
  if (trimmed === '/summary') { openSummaryModal('summary'); return; }
  if (trimmed === '/handoff') {
    if (!state.activeId) { showToast('请先进入一个会话再执行上下文交接', 'error'); return false; }
    await workspace.handoff();
    return;
  }

  if (!state.activeId) {
    showToast('请先选择或发起一个会话再执行斜杠命令', 'error');
    return false;
  }
  const res = await postJson(`/api/conversations/${state.activeId}/slash`, { command: trimmed });
  showToast(res.message);
  if (trimmed.startsWith('/mode') || trimmed.startsWith('/model')) {
    await refreshActiveConversation();
    await loadConversations();
  }
}

// ---- Image Upload / Paste ----

async function uploadAttachments(files, destination = composerDraft()) {
  const projectPath = workspace.path();
  const key = composerKey;
  const room = workspace.draftRoomKey();
  destination.uploads = (destination.uploads || 0) + files.length;
  if (composerDraft() === destination) renderAttachmentStrips();
  for (const file of files) {
    try {
      const isImage = file.type.startsWith('image/');
      const maxMb = isImage ? 15 : 10;
      if (file.size > maxMb * 1024 * 1024) throw new Error(`${file.name} 超过 ${maxMb} MB 限制`);
      const encoded = await new Promise((resolve, reject) => {
        const reader = new FileReader();
        reader.onload = () => resolve(reader.result);
        reader.onerror = () => reject(new Error(`无法读取 ${file.name}`));
        reader.readAsDataURL(file);
      });
      const payload = isImage ? { dataUrl: encoded, fileName: file.name || 'paste.png' }
        : { base64Content: encoded, fileName: file.name || 'file.txt' };
      const ref = await postJson('/api/attachments/' + (isImage ? 'image' : 'file'), payload);
      destination.attachments.push(ref);
    } catch (error) {
      if (!error.reported) showToast(error.message || '附件上传失败', 'error');
    } finally {
      destination.uploads--;
      if (composerDraft() === destination) {
        renderAttachmentStrips();
        workspace.persist();
      } else if (drafts.get(key) === destination) {
        saveInactiveDraft(key, destination);
        workspace.saveDraft(projectPath, room, destination);
      }
    }
  }
}

// ---- Modals: Create (with Presets), Arena, Summary, Stats, Settings ----

// ---- Shared Multi-Role Slot Builder (Team Manager & Group Create) ----

const ROLE_HANDLE_ALIASES = {
  lead: 'lead',
  coordinator: 'lead',
  pm: 'pm',
  product: 'pm',
  architect: 'architect',
  research: 'architect',
  planner: 'architect',
  plan: 'architect',
  designer: 'designer',
  ui: 'designer',
  ux: 'designer',
  design: 'designer',
  coder: 'coder',
  dev: 'coder',
  developer: 'coder',
  engineer: 'coder',
  frontend: 'frontend',
  fe: 'frontend',
  backend: 'backend',
  be: 'backend',
  devops: 'devops',
  ops: 'devops',
  sre: 'devops',
  reviewer: 'reviewer',
  review: 'reviewer',
  audit: 'reviewer',
  qa: 'qa',
  test: 'qa',
  tester: 'qa',
  qc: 'qa'
};

const ROLE_STAGE_LABELS = {
  0: '主持调度',
  1: '规划与设计',
  2: '开发与落地',
  3: '审查与验收'
};

const ROLE_APPEND_ORDER = ['lead', 'coder', 'reviewer', 'architect', 'qa', 'frontend', 'backend', 'designer', 'pm', 'devops'];

function getTeamRoleCatalog() {
  return Array.isArray(state.roleCatalog) && state.roleCatalog.length > 0
    ? state.roleCatalog
    : DEFAULT_TEAM_ROLE_CATALOG;
}

function findBuiltInRoleByKey(key) {
  const clean = String(key || '').trim().toLowerCase();
  if (!clean) return null;
  return getTeamRoleCatalog().find((r) => r.key.toLowerCase() === clean) || null;
}

function resolveBuiltInRole(role) {
  if (!role) return null;
  if (role.roleKey) {
    const exact = findBuiltInRoleByKey(role.roleKey);
    if (exact) return exact;
  }
  const cleanHandle = String(role.handle || '').trim().replace(/^@+/, '').toLowerCase();
  if (cleanHandle) {
    const mappedExact = ROLE_HANDLE_ALIASES[cleanHandle];
    if (mappedExact) {
      const hit = findBuiltInRoleByKey(mappedExact);
      if (hit) return hit;
    }
    const baseHandle = cleanHandle.replace(/(?:-\d+|\d+)$/, '');
    if (baseHandle && ROLE_HANDLE_ALIASES[baseHandle]) {
      const hit = findBuiltInRoleByKey(ROLE_HANDLE_ALIASES[baseHandle]);
      if (hit) return hit;
    }
  }
  const title = String(role.roleTitle || '').trim().toLowerCase();
  if (title) {
    if (title.includes('主持') || title.includes('统筹')) return findBuiltInRoleByKey('lead');
    if (title.includes('产品') || title.includes('需求')) return findBuiltInRoleByKey('pm');
    if (title.includes('架构') || title.includes('调研') || title.includes('方案')) return findBuiltInRoleByKey('architect');
    if (title.includes('ui') || title.includes('交互') || title.includes('设计') || title.includes('视觉')) return findBuiltInRoleByKey('designer');
    if (title.includes('前端')) return findBuiltInRoleByKey('frontend');
    if (title.includes('后端')) return findBuiltInRoleByKey('backend');
    if (title.includes('运维') || title.includes('部署') || title.includes('发布')) return findBuiltInRoleByKey('devops');
    if (title.includes('审查') || title.includes('评审') || title.includes('审计')) return findBuiltInRoleByKey('reviewer');
    if (title.includes('测试') || title.includes('验收') || title.includes('质检') || title.includes('qa')) return findBuiltInRoleByKey('qa');
    if (title.includes('代码实现') || title.includes('编码') || title.includes('开发')) return findBuiltInRoleByKey('coder');
  }
  return null;
}

function cleanSlotHandleBase(raw, fallback = 'member') {
  const cleaned = String(raw || '').trim().replace(/^@+/, '').replace(/[^a-zA-Z0-9_\-\u4e00-\u9fa5]/g, '');
  return cleaned || fallback;
}

function computeAssignedHandles(roleEntries) {
  const used = new Set();
  return roleEntries.map((entry) => {
    const base = cleanSlotHandleBase(entry.builtIn ? entry.builtIn.defaultHandle : entry.legacyHandle, 'member');
    let candidate = base;
    let suffix = 2;
    while (used.has(candidate.toLowerCase())) {
      candidate = `${base}-${suffix++}`;
    }
    used.add(candidate.toLowerCase());
    return candidate;
  });
}

function pickNextBuiltInRoleForAppend(currentSlots) {
  const usedKeys = new Set(
    currentSlots
      .map((s) => resolveBuiltInRole(s)?.key)
      .filter(Boolean)
  );
  for (const key of ROLE_APPEND_ORDER) {
    if (!usedKeys.has(key)) {
      const hit = findBuiltInRoleByKey(key);
      if (hit) return hit;
    }
  }
  return findBuiltInRoleByKey('coder') || getTeamRoleCatalog()[0];
}

function buildRoleSelectOptionsHtml(selectedKey, legacyInfo = null) {
  const catalog = getTeamRoleCatalog();
  const groups = new Map();
  for (const r of catalog) {
    if (!groups.has(r.stage)) groups.set(r.stage, []);
    groups.get(r.stage).push(r);
  }
  let html = '';
  if (legacyInfo) {
    html += `<optgroup label="历史自定义岗位（兼容）">` +
      `<option value="__legacy__" selected data-legacy-title="${escapeHtml(legacyInfo.title)}" data-legacy-handle="${escapeHtml(legacyInfo.handle)}">${escapeHtml(legacyInfo.title || legacyInfo.handle || '自定义岗位')}（历史自定义）</option>` +
      `</optgroup>`;
  }
  const sortedStages = [...groups.keys()].sort((a, b) => a - b);
  for (const stage of sortedStages) {
    const label = groups.get(stage)[0]?.stageLabel || ROLE_STAGE_LABELS[stage] || '协作岗位';
    const opts = groups.get(stage).map((r) =>
      `<option value="${escapeHtml(r.key)}" ${!legacyInfo && r.key === selectedKey ? 'selected' : ''}>${escapeHtml(r.title)}</option>`
    ).join('');
    html += `<optgroup label="${escapeHtml(label)}">${opts}</optgroup>`;
  }
  return html;
}

function newRoleSlot(defRole, agentId = '', isModerator = false) {
  return {
    roleKey: defRole.key,
    roleTitle: defRole.title,
    handle: defRole.defaultHandle,
    agentId,
    modelOverride: '',
    rolePrompt: defRole.defaultPrompt,
    isModerator
  };
}

function renderRoleSlotsInto(container, prefix, roles, { allowAutoAgent = false } = {}) {
  const usable = getExecutableAgents();
  const catalog = getTeamRoleCatalog();
  const defaultLead = findBuiltInRoleByKey('lead') || catalog[0];
  const defaultCoder = findBuiltInRoleByKey('coder') || catalog[1] || defaultLead;
  const safeRoles = Array.isArray(roles) && roles.length > 0
    ? roles
    : (usable.length > 0
      ? usable.slice(0, 2).map((a, idx) => newRoleSlot(idx === 0 ? defaultLead : defaultCoder, a.id, idx === 0))
      : [newRoleSlot(defaultLead, '', true)]);

  const roleEntries = safeRoles.map((r, idx) => {
    const builtIn = resolveBuiltInRole(r);
    const legacyHandle = cleanSlotHandleBase(r.handle, `role${idx + 1}`);
    const legacyTitle = String(r.roleTitle || '').trim() || legacyHandle;
    return { raw: r, builtIn, legacyHandle, legacyTitle };
  });
  const assignedHandles = computeAssignedHandles(roleEntries);

  const hasMod = safeRoles.some((r) => r.isModerator);
  container.innerHTML = roleEntries.map((entry, idx) => {
    const r = entry.raw;
    const builtIn = entry.builtIn;
    const assignedHandle = assignedHandles[idx];
    const resolvedAgentId = r.agentId || (allowAutoAgent ? '' : (usable[idx % Math.max(1, usable.length)]?.id || ''));
    const selectedAgent = state.agents.find((a) => a.id === resolvedAgentId) || null;
    const agentOpts = (allowAutoAgent ? `<option value="" ${!resolvedAgentId ? 'selected' : ''}>自动分配（按可用智能体）</option>` : '') +
      buildAgentSelectOptionsHtml(resolvedAgentId, usable, true);
    const { html: modelHtml } = buildAgentModelOptionsHtml(selectedAgent, r.modelOverride || '', false, '跟随智能体默认');
    const isMod = r.isModerator || (!hasMod && idx === 0);

    const legacyInfo = builtIn ? null : { title: entry.legacyTitle, handle: entry.legacyHandle };
    const roleOpts = buildRoleSelectOptionsHtml(builtIn?.key || '', legacyInfo);

    const rawPrompt = String(r.rolePrompt || '').trim();
    const promptValue = builtIn ? (rawPrompt || builtIn.defaultPrompt) : rawPrompt;
    const isCustomized = builtIn
      ? (promptValue !== builtIn.defaultPrompt)
      : rawPrompt.length > 0;
    const showReset = !!builtIn && isCustomized;

    return `<div class="team-role-slot" data-slot-prefix="${escapeHtml(prefix)}" data-slot-idx="${idx}" data-slot-prompt-custom="${isCustomized ? '1' : '0'}" data-resolved-handle="${escapeHtml(assignedHandle)}">` +
      `<div class="team-slot-head">` +
        `<select class="select-full team-slot-role-select" data-slot-role aria-label="选择岗位" title="选择系统内置岗位">${roleOpts}</select>` +
        `<span class="team-slot-handle-badge" data-slot-handle-badge title="系统自动分配的 @别名">@${escapeHtml(assignedHandle)}</span>` +
        `<label class="checkbox-row" style="flex-shrink:0;"><input type="radio" name="${escapeHtml(prefix)}SlotMod" value="${idx}" ${isMod ? 'checked' : ''} />主持</label>` +
        `<button class="btn btn-ghost btn-xs team-slot-move" data-slot-up="${idx}" ${idx === 0 ? 'disabled' : ''} title="上移角色" type="button">↑</button>` +
        `<button class="btn btn-ghost btn-xs team-slot-move" data-slot-down="${idx}" ${idx === safeRoles.length - 1 ? 'disabled' : ''} title="下移角色" type="button">↓</button>` +
        `<button class="btn btn-danger btn-xs team-slot-del" data-slot-del="${idx}" title="移除此角色" type="button">✕</button>` +
      `</div>` +
      `<div class="grid-2">` +
        `<select class="select-full" data-slot-agent title="选择执行此角色的智能体 CLI">${agentOpts}</select>` +
        `<select class="select-full" data-slot-model title="选择此角色使用的模型（可与同智能体其他角色相同或不同）">${modelHtml}</select>` +
      `</div>` +
      `<div class="team-slot-prompt-row">` +
        `<input class="input-compact" style="font-size:12px;" data-slot-prompt value="${escapeHtml(promptValue)}" placeholder="岗位职责提示词（选岗后自动带出，可按项目微调）" />` +
        `<button class="btn btn-ghost btn-xs team-slot-prompt-reset" data-slot-prompt-reset type="button" title="恢复该岗位内置默认提示词"${showReset ? '' : ' hidden'}>恢复默认</button>` +
      `</div>` +
    `</div>`;
  }).join('');
  initCustomSelects();
}

function roleSlotEntries(container, prefix) {
  const rows = container.querySelectorAll(`.team-role-slot[data-slot-prefix="${prefix}"]`);
  return [...rows].map((row, idx) => {
    const select = row.querySelector('[data-slot-role]');
    const legacy = select?.selectedOptions[0]?.dataset;
    const builtIn = findBuiltInRoleByKey(select?.value);
    return { row, builtIn, legacyTitle: legacy?.legacyTitle || `角色${idx + 1}`,
      legacyHandle: legacy?.legacyHandle || `role${idx + 1}` };
  });
}

function collectRoleSlotsFrom(container, prefix) {
  return roleSlotEntries(container, prefix).map(({ row, builtIn, legacyTitle, legacyHandle }) => ({
    roleKey: builtIn?.key || '',
    roleTitle: builtIn?.title || legacyTitle,
    handle: row.dataset.resolvedHandle || builtIn?.defaultHandle || legacyHandle,
    agentId: row.querySelector('[data-slot-agent]')?.value || '',
    modelOverride: row.querySelector('[data-slot-model]')?.value || '',
    rolePrompt: row.querySelector('[data-slot-prompt]')?.value.trim() || builtIn?.defaultPrompt || '',
    isModerator: !!row.querySelector('input[type="radio"]:checked')
  }));
}

function appendRoleSlotTo(container, prefix, options = {}) {
  const current = collectRoleSlotsFrom(container, prefix);
  const usable = getExecutableAgents();
  const nextAgent = usable[current.length % Math.max(1, usable.length)];
  const nextRole = pickNextBuiltInRoleForAppend(current);
  current.push(newRoleSlot(nextRole, nextAgent?.id || '', current.length === 0));
  renderRoleSlotsInto(container, prefix, current, options);
}

function updateRolePrompt(slot, builtIn, reset = false) {
  const prompt = slot.querySelector('[data-slot-prompt]');
  if (reset && builtIn) prompt.value = builtIn.defaultPrompt;
  const custom = prompt.value.trim() !== (builtIn?.defaultPrompt || '');
  slot.dataset.slotPromptCustom = custom ? '1' : '0';
  slot.querySelector('[data-slot-prompt-reset]').hidden = !(builtIn && custom);
}

function bindRoleSlotContainer(container, prefix, options = {}) {
  if (!container) return;
  const markDirty = () => {
    if (prefix === 'team') setTeamEditorDirty(true);
  };
  const slotRole = slot => findBuiltInRoleByKey(slot.querySelector('[data-slot-role]').value);
  container.oninput = ({ target }) => {
    markDirty();
    if (target.matches('[data-slot-prompt]')) {
      const row = target.closest('.team-role-slot');
      updateRolePrompt(row, slotRole(row));
    }
  };
  container.onchange = ({ target }) => {
    markDirty();
    const row = target.closest('.team-role-slot');
    if (!row) return;
    if (target.matches('[data-slot-role]')) {
      const entries = roleSlotEntries(container, prefix);
      const handles = computeAssignedHandles(entries);
      entries.forEach(({ row }, i) => {
        row.dataset.resolvedHandle = handles[i];
        row.querySelector('[data-slot-handle-badge]').textContent = `@${handles[i]}`;
      });
      const reset = row.dataset.slotPromptCustom !== '1' || !row.querySelector('[data-slot-prompt]').value.trim();
      updateRolePrompt(row, slotRole(row), reset);
    } else if (target.matches('[data-slot-agent]')) {
      const model = row.querySelector('[data-slot-model]');
      const agent = state.agents.find(a => a.id === target.value);
      model.innerHTML = buildAgentModelOptionsHtml(agent, '', false, '跟随智能体默认').html;
      syncCustomSelect(model);
    }
  };
  container.onclick = ({ target }) => {
    const reset = target.closest('[data-slot-prompt-reset]');
    if (reset) {
      const row = reset.closest('.team-role-slot');
      updateRolePrompt(row, slotRole(row), true);
      markDirty();
      row.querySelector('[data-slot-prompt]').focus({ preventScroll: true });
      return;
    }
    const button = target.closest('[data-slot-up], [data-slot-down], [data-slot-del]');
    if (!button || button.disabled) return;
    const { slotUp, slotDown, slotDel } = button.dataset;
    const index = Number(slotUp ?? slotDown ?? slotDel);
    const roles = collectRoleSlotsFrom(container, prefix);
    if (!roles[index]) return;
    const deleting = slotDel !== undefined;
    if (deleting && roles.length === 1) return showToast('团队至少需保留 1 个角色', 'error');
    const next = deleting ? Math.min(index, roles.length - 2) : index + (slotUp !== undefined ? -1 : 1);
    if (!roles[next]) return;
    const [moved] = roles.splice(index, 1);
    if (!deleting) roles.splice(next, 0, moved);
    markDirty();
    renderRoleSlotsInto(container, prefix, roles, options);
    const direction = slotUp !== undefined ? 'up' : 'down';
    const focus = container.querySelector(`[data-slot-${direction}="${next}"]:enabled`) ||
      container.querySelector(`[data-slot-up="${next}"]:enabled, [data-slot-down="${next}"]:enabled, [data-slot-del="${next}"]`);
    focus?.focus({ preventScroll: true });
  };
}

function renderCreatePresets() {
  $('createPresetsWrap').hidden = state.createKind !== 'group' || state.presets.length === 0;
  $('createPresetsList').innerHTML = state.presets.map(p =>
    `<div class="preset-pill-wrap"><button class="preset-pill-card" data-apply-preset="${escapeHtml(p.id)}" type="button">` +
    `<div class="preset-pill-name">${escapeHtml(p.name)}</div><div class="preset-pill-desc">${escapeHtml(p.description || '')}</div></button>` +
    (p.isCustom ? `<button class="preset-del-btn" data-del-preset="${escapeHtml(p.id)}" title="删除自定义团队" type="button">✕</button>` : '') +
    '</div>').join('');
}

function openCreateModal(kind, preferredWorkspace = null) {
  state.createKind = kind;
  $('modalCreateTitle').textContent = kind === 'group' ? '新建协同群聊' : '新建单聊线程';
  $('createGroupOptions').hidden = kind !== 'group';
  renderCreatePresets();
  if ($('btnAddCreateRoleSlot')) $('btnAddCreateRoleSlot').hidden = kind !== 'group';
  if ($('btnSaveAsPreset')) $('btnSaveAsPreset').hidden = kind !== 'group';
  $('createTitle').value = '';
  $('createWorkspace').value = preferredWorkspace || currentWorkspacePath() || state.settings.defaultWorkspace;
  $('createGroupMode').value = state.settings.defaultGroupMode || 'mention';
  syncCustomSelect($('createGroupMode'));
  setHopLimitSelectValue($('createMaxHops'), state.settings.defaultMaxAutoHops ?? 3);
  if ($('createStageApproval')) $('createStageApproval').checked = !!state.settings.defaultRequireStageApproval;
  $('createUseWorktree').checked = !!(state.heroUseWorktree ?? state.settings.defaultUseWorktree);

  if (kind === 'group') {
    renderRoleSlotsInto($('createMembersPicker'), 'create', [], { allowAutoAgent: false });
  } else {
    const usable = getExecutableAgents();
    $('createMembersPicker').innerHTML = usable.map((a, idx) =>
      `<div class="picker-row">` +
        `<input type="radio" name="pickAgent" value="${escapeHtml(a.id)}" ${idx === 0 ? 'checked' : ''} />` +
        `<div>` +
          `<div style="font-weight:600;font-size:13px;display:flex;align-items:center;gap:4px;flex-wrap:wrap;"><span class="mini-dot" style="background:${escapeHtml(a.color)};margin-right:2px;"></span>${escapeHtml(a.name)} (@${escapeHtml(a.handle)}) ${authBadgeHtml(a)}</div>` +
          `<input class="input-compact" style="margin-top:4px;font-size:12px;" data-pick-role="${escapeHtml(a.id)}" placeholder="职责设定（可选）" />` +
          `<select class="select-full" style="margin-top:4px;" data-pick-model="${escapeHtml(a.id)}" title="指定本次单聊模型">${buildAgentModelOptionsHtml(a, '', false, '跟随全局默认').html}</select>` +
        `</div>` +
        `<span></span>` +
      `</div>`
    ).join('');
    initCustomSelects();
  }

  $('modalCreate').hidden = false;
}

function applyTeamPreset(presetId) {
  const preset = state.presets.find((p) => p.id === presetId);
  if (!preset) return;
  $('createTitle').value = preset.name;
  $('createGroupMode').value = preset.GroupMode || preset.groupMode;
  syncCustomSelect($('createGroupMode'));
  setHopLimitSelectValue($('createMaxHops'), preset.maxAutoHops ?? state.settings.defaultMaxAutoHops ?? 3);
  if ($('createStageApproval')) $('createStageApproval').checked = !!preset.requireStageApproval;
  $('createUseWorktree').checked = !!preset.useWorktree;

  renderRoleSlotsInto($('createMembersPicker'), 'create', preset.roles || [], { allowAutoAgent: false });
  showToast(`已套用团队「${preset.name}」`);
}

let arenaListRequest = 0;
let arenaDetailRequest = 0;
let displayedArenaId = null;

async function openArenaModal() {
  const request = ++arenaListRequest;
  syncArenaModelSelects();
  $('modalArena').hidden = false;
  const runs = await api('/api/arena');
  if (request !== arenaListRequest || $('modalArena').hidden) return;
  $('arenaHistorySelect').innerHTML = `<option value="">-- 选择历史竞速 --</option>` +
    runs.map((r) => `<option value="${escapeHtml(r.id)}">${escapeHtml(r.title)} (${escapeHtml(r.status)})</option>`).join('');
  if (!runs.some(run => run.id === state.activeArenaId)) state.activeArenaId = runs[0]?.id || null;
  $('arenaHistorySelect').value = state.activeArenaId || '';
  syncCustomSelect($('arenaHistorySelect'));
  await refreshArenaDetail();
}

function formatColoredDiff(diffText) {
  if (!diffText) return '暂无代码改动';
  return diffText.split('\n').map((line) => {
    const safe = escapeHtml(line);
    if (line.startsWith('+') && !line.startsWith('+++')) return `<div class="diff-add">${safe}</div>`;
    if (line.startsWith('-') && !line.startsWith('---')) return `<div class="diff-del">${safe}</div>`;
    if (line.startsWith('@@')) return `<div class="diff-hunk">${safe}</div>`;
    return `<div>${safe}</div>`;
  }).join('');
}

async function refreshArenaDetail() {
  const id = state.activeArenaId;
  const request = ++arenaDetailRequest;
  clearTimeout(state.arenaPollTimer);
  if (!id || id !== displayedArenaId) {
    displayedArenaId = null;
    $('arenaActions').hidden = true;
    $('arenaOutcome').hidden = true;
    $('arenaChecksA').replaceChildren();
    $('arenaChecksB').replaceChildren();
    $('arenaCommands').value = '';
    $('adoptionMode').value = 'choose';
    syncCustomSelect($('adoptionMode'));
    $('arenaCompareGrid').hidden = true;
    $('btnAdoptA').hidden = $('btnAdoptB').hidden = true;
  }
  if (!id || $('modalArena').hidden) return;
  const d = await api(`/api/arena/${id}`);
  if (request !== arenaDetailRequest || id !== state.activeArenaId || $('modalArena').hidden) return;
  displayedArenaId = id;
  const r = d.run;
  $('arenaCompareGrid').hidden = false;
  $('arenaNameA').textContent = r.agentAName;
  $('arenaNameB').textContent = r.agentBName;
  $('arenaBranchA').textContent = r.branchA || 'worktree';
  $('arenaBranchB').textContent = r.branchB || 'worktree';
  $('arenaStatusA').textContent = d.taskA?.status || '-';
  $('arenaStatusB').textContent = d.taskB?.status || '-';
  $('arenaReplyA').innerHTML = renderMarkdown(d.replyA || '执行中，请稍候…');
  $('arenaReplyB').innerHTML = renderMarkdown(d.replyB || '执行中，请稍候…');
  $('arenaDiffA').innerHTML = formatColoredDiff(d.diffA?.diffText || d.diffA?.statusShort);
  $('arenaDiffB').innerHTML = formatColoredDiff(d.diffB?.diffText || d.diffB?.statusShort);

  const canAdopt = r.status === 'ready';
  $('arenaActions').hidden = false;
  $('arenaTarget').textContent = `合并目标 · ${d.targetBranch || '未检出分支'}`;
  $('arenaTarget').dataset.branch = d.targetBranch || '';
  $('arenaCheck').disabled = !canAdopt;
  for (const side of ['A','B']) {
    const usage = d['usage' + side];
    const diff = d['diff' + side];
    $('arenaUsage' + side).textContent = `${diff?.total || 0} 个文件` + (usage ? ` · ${usage.inputTokens + usage.outputTokens} Tokens · ${usage.durationMs} ms` : '');
    if (diff?.statusShort) $('arenaDiff' + side).innerHTML = formatColoredDiff(diff.statusShort + '\n' + diff.diffText);
  }
  $('btnAdoptA').hidden = !(canAdopt && d.taskA?.status === 'completed');
  $('btnAdoptB').hidden = !(canAdopt && d.taskB?.status === 'completed');

  clearTimeout(state.arenaPollTimer);
  if (!$('modalArena').hidden && (d.taskA?.status === 'running' || d.taskB?.status === 'running')) {
    state.arenaPollTimer = setTimeout(refreshArenaDetail, 1800);
  }
}

let summaryRequest;
let summaryView = 0;
const summarySubmissions = new Map();

function updateSummaryControls() {
  const operation = summarySubmissions.get(state.activeId);
  const busy = !!(summaryRequest || operation);
  for (const id of ['btnRunSummarize', 'btnCopySummary', 'btnSummaryToChat', 'btnPushGhPr', 'summaryFormatSelect']) $(id).disabled = busy;
  $('summaryOutput').readOnly = busy;
  $('summaryOutput').setAttribute('aria-busy', String(busy));
  $('summaryPrTitle').readOnly = busy;
  $('btnRunSummarize').textContent = summaryRequest ? '正在生成…' : '立即生成';
  $('btnSummaryToChat').textContent = operation === 'chat' ? '正在发送…' : '发送到当前群聊';
  $('btnPushGhPr').textContent = operation === 'pr' ? '正在创建…' : '调用 gh 创建 PR';
}
function cancelSummaryRequest() {
  summaryView++;
  summaryRequest?.abort();
  summaryRequest = null;
  updateSummaryControls();
}

async function submitSummary(operation) {
  const id = state.activeId;
  if (!id || summaryRequest || summarySubmissions.has(id)) return;
  const text = $('summaryOutput').value;
  if (operation === 'chat' && !text.trim()) { showToast('请先生成总结内容', 'error'); return; }
  const view = summaryView;
  summarySubmissions.set(id, operation);
  updateSummaryControls();
  try {
    if (operation === 'pr') {
      const title = $('summaryPrTitle').value.trim() || 'ChorusCode PR';
      const res = await postJson(`/api/conversations/${id}/git/pr`, { title, body: text });
      showToast(`PR 已创建: ${res.url}`);
    } else {
      const format = $('summaryFormatSelect').value;
      const title = format === 'pr' ? 'PR 描述汇总' : format === 'commit' ? 'Commit 提交信息' : '群聊复盘总结';
      await postJson(`/api/conversations/${id}/system-message`, { title, content: text.trim() });
      if (view === summaryView && state.activeId === id) $('modalSummary').hidden = true;
      showToast('总结已发送到原群聊');
    }
  } catch (error) {
    if (!error.reported) showToast(error.message, 'error');
  } finally {
    summarySubmissions.delete(id);
    updateSummaryControls();
  }
}

function openSummaryModal(defaultFormat = 'summary') {
  if (!state.activeId) {
    showToast('请先进入一个群聊会话', 'error');
    return;
  }
  cancelSummaryRequest();
  $('summaryFormatSelect').value = defaultFormat;
  syncCustomSelect($('summaryFormatSelect'));
  $('summaryPrTitle').value = state.detail?.conversation?.title || '';
  $('summaryOutput').value = '';
  $('modalSummary').hidden = false;
}

let statsRequest = 0;
async function openStatsModal(messageId = null) {
  const seq = ++statsRequest;
  const group = $('statsGroup');
  const single = Number.isSafeInteger(messageId);
  const rows = await api('/api/usage?' + (single ? `messageId=${messageId}` : `group=${group.value}`));
  if (seq !== statsRequest) return;
  group.parentElement.hidden = single;
  group.onchange = () => openStatsModal();
  const sum = key => rows.reduce((total, row) => total + row[key], 0);
  const price = (known, turns, cost) => known ? `$${cost.toFixed(4)}${known < turns ? '（部分）' : ''}` : '未知';
  const box = (label, value) => `<div class="stat-box"><div class="stat-val">${value}</div><div class="stat-lbl">${label}</div></div>`;
  $('statsOverview').innerHTML =
    box('发言轮次', sum('turns')) + box('总执行耗时', (sum('duration') / 1000).toFixed(1) + 's') +
    box('Tokens', (sum('input') + sum('output')).toLocaleString()) + box('API 费用', price(sum('known'), sum('turns'), sum('cost')));
  $('statsAgentList').innerHTML = rows.map(row => {
    const first = row.firstMs == null ? '未知' : `${Math.round(row.firstMs)} ms`;
    const kind = !row.estimated ? '实测' : row.estimated === row.turns ? '估算' : `${row.estimated} 轮估算`;
    const name = single ? `${row.name} · ${row.model || '默认模型'} · ${row.status}` : row.name;
    return `<div class="stat-agent-row" style="overflow-wrap:anywhere"><strong>${escapeHtml(name)}</strong>` +
      `<div class="rc-desc">${row.turns} 轮 · 失败 ${row.failures} · 首字 ${first} · ${(row.duration/1000).toFixed(1)}s</div>` +
      `<div class="rc-desc">输入 ${row.input} · 输出 ${row.output} Tokens（${kind}） · 费用 ${price(row.known, row.turns, row.cost)}</div>` +
      (row.error ? `<div>${escapeHtml(row.error)}</div>` : '') + '</div>';
  }).join('') || '暂无执行记录';

  $('modalStats').hidden = false;
}

const settingCheckboxes = {
  notifyOnTurnComplete: 'settingNotifyComplete',
  showTrayNotifications: 'settingShowTrayTip',
  autoInjectProjectRules: 'settingAutoInjectRules',
  accentGlow: 'settingAccentGlow',
  compactMessages: 'settingCompactMessages',
  sendOnEnter: 'settingSendOnEnter',
  defaultRequireStageApproval: 'settingDefaultStageApproval',
  defaultUseWorktree: 'settingDefaultWorktree'
};
let initialSettingsForm;

function openSettingsModal(initialTab = 'general', highlightAgentId = null) {
  if (state.agents.some(a => a.id === highlightAgentId && isModelProvider(a))) initialTab = 'relays';
  const s = state.settings;
  if (!$('modalSettings').hidden) {
    switchSettingsTab(initialTab);
    return;
  }
  if (state.updateState) renderUpdateState(state.updateState);
  else api('/api/update/status').then(renderUpdateState).catch(() => {});
  state.dirtyAgentIds.clear();
  for (const [name, value] of [['settingCloseAction', s.closeAction || 'ask'], ['settingPermPolicy', s.permissionPolicy || 'auto']]) {
    document.querySelectorAll(`input[name="${name}"]`).forEach((r) => { r.checked = r.value === value; });
  }
  $('settingTranslateThinking').checked = s.autoTranslateThinking !== false;
  thinkingTrace.populateModels($('settingTranslationModel'));
  for (const [key, id] of Object.entries(settingCheckboxes)) $(id).checked = s[key];
  $('settingDefaultWorkspace').value = s.defaultWorkspace || '';
  $('settingUpdateCheckInterval').value = String(s.updateCheckIntervalSeconds ?? 3600);
  const prefs = getVisualPrefs();
  document.querySelectorAll('#settingVisualTheme [data-visual-theme]').forEach((b) => {
    b.classList.toggle('active', b.dataset.visualTheme === prefs.theme);
  });
  document.querySelectorAll('#settingParticleDensity [data-particle-density]').forEach((b) => {
    b.classList.toggle('active', Number(b.dataset.particleDensity) === prefs.density);
  });
  setHopLimitSelectValue($('settingDefaultHops'), s.defaultMaxAutoHops ?? 3);
  for (const [id, value] of [
    ['settingStartupView', s.startupView || 'new'],
    ['settingDefaultMode', s.defaultGroupMode || 'mention'],
    ['settingMaxReworkLoops', String(s.maxReworkLoops ?? 2)]
  ]) {
    const select = $(id);
    select.value = value;
    syncCustomSelect(select);
  }
  failoverSettings.render();
  initialSettingsForm = readSettingsForm();

  renderAgentManagerList();
  switchSettingsTab(initialTab);
  $('modalSettings').hidden = false;
  if (highlightAgentId) {
    setTimeout(() => {
      const card = document.querySelector(`[data-mgr-agent="${CSS.escape(highlightAgentId)}"]`);
      card?.scrollIntoView({ behavior: 'smooth', block: 'center' });
    }, 60);
  }
}

function switchSettingsTab(tab) {
  document.querySelectorAll('.settings-nav-item').forEach((b) => b.classList.toggle('active', b.dataset.settingsTab === tab));
  const name = String(tab || 'general');
  const paneId = `settingsTab${name[0].toUpperCase()}${name.slice(1)}`;
  const pane = $(paneId) || $('settingsTabGeneral');
  document.querySelectorAll('.settings-pane').forEach((p) => p.classList.toggle('active', p === pane));
  syncUpdateAttentionDots();
}

function parseEnvLines(text) {
  const map = {};
  for (const raw of (text || '').split(/\r?\n/)) {
    const line = raw.trim();
    if (!line || line.startsWith('#')) continue;
    const eq = line.indexOf('=');
    if (eq <= 0) continue;
    const k = line.slice(0, eq).trim();
    const v = line.slice(eq + 1).trim();
    if (k) map[k] = v;
  }
  return map;
}

function authBadgeHtml(a) {
  const st = a.authStatus || 'unknown';
  const cls = st === 'logged_in' ? 'logged-in'
    : st === 'custom_api' ? 'custom-api'
    : st === 'logged_out' ? 'logged-out' : 'unknown';
  const txt = a.authSummary || (st === 'logged_in' ? '已登录' : st === 'logged_out' ? '未登录' : '按需登录');
  return `<span class="auth-badge ${cls}">${escapeHtml(txt)}</span>`;
}

const agentCardHtmlCache = new WeakMap();

function togglePasswordVisibility(input, button) {
  if (!input || !button) return;
  const show = input.type === 'password';
  input.type = show ? 'text' : 'password';
  button.textContent = show ? '🙈' : '👁';
}

const relayRequests = new WeakMap();
function setRelayStatus(el, tone, text) {
  if (!el) return;
  relayRequests.get(el)?.abort();
  relayRequests.delete(el);
  const base = el.classList.contains('relay-form-status') ? 'relay-form-status' : 'relay-card-status';
  el.className = `rc-desc ${base}${tone ? ` ${tone}` : ''}`;
  el.textContent = text;
}

function applyRelayModelPreview(selectEl, inputEl, models, emptyLabel, hideInputWhenListed) {
  if (!selectEl) return;
  const typed = inputEl?.value.trim() || '';
  const agent = { driver: 'OpenAiCompatible', availableModels: models, defaultModel: typed, cliDefaultModel: models[0]?.id || '' };
  const { html, isCustomSelected } = buildAgentModelOptionsHtml(agent, typed, true, emptyLabel);
  selectEl.innerHTML = html;
  if (!typed && models.length > 0) {
    if (inputEl) inputEl.value = models[0].id;
    selectEl.value = models[0].id;
    if (hideInputWhenListed && inputEl) inputEl.hidden = true;
  } else if (hideInputWhenListed && inputEl) {
    inputEl.hidden = !isCustomSelected;
  }
  syncCustomSelect(selectEl);
}

function readRelayCardRequest(card, id) {
  if (!card) return null;
  const endpointEl = card.querySelector('[data-mgr-baseurl]');
  if (endpointEl && !endpointEl.reportValidity()) return null;
  const clearKey = card.querySelector('[data-mgr-clear-key]')?.checked;
  return {
    modelSelect: card.querySelector('[data-mgr-model-select]'),
    modelInput: card.querySelector('[data-mgr-model]'),
    status: card.querySelector('[data-relay-card-status]'),
    body: {
      customBaseUrl: endpointEl?.value.trim() || '',
      customApiKey: clearKey ? null : card.querySelector('[data-mgr-apikey]')?.value.trim() || null,
      // Supplying the saved ID tells the server to reuse its key for an empty input.
      agentId: clearKey ? null : id,
      protocol: card.querySelector('[data-mgr-protocol]')?.value || 'openai-completions'
    }
  };
}

function beginRelayAction(status, pending) {
  setRelayStatus(status, '', pending);
  const request = new AbortController();
  relayRequests.set(status, request);
  return request;
}

async function runRelayAction({ button, status, pending, url, body, onResult, errorStatus, errorToast }) {
  button.disabled = true;
  const request = beginRelayAction(status, pending);
  const current = () => !request.signal.aborted && status.isConnected && button.isConnected;
  try {
    const res = await postJson(url, body, { signal: request.signal, silent: true });
    if (current()) onResult(res);
  } catch (err) {
    if (!current()) return;
    setRelayStatus(status, 'is-err', err.message || errorStatus);
    if (errorToast) showToast(err.message || errorToast, 'error');
  } finally {
    if (relayRequests.get(status) === request) relayRequests.delete(status);
    button.disabled = false;
  }
}

function renderAgentManagerList() {
  const agents = [], relays = [];
  for (const agent of state.agents) (isModelProvider(agent) ? relays : agents).push(agent);
  renderAgentCards($('agentManagerList'), agents);
  renderAgentCards($('relayManagerList'), relays, true);
  $('relayEmpty').hidden = relays.length > 0;
  initCustomSelects();
}

function renderAgentCards(host, agents, relay = false) {
  const existing = new Map([...host.children].map(card => [card.dataset.mgrAgent, card]));
  const template = document.createElement('template');
  let cursor = host.firstElementChild;
  for (const agent of agents) {
    let card = existing.get(agent.id);
    existing.delete(agent.id);
    const dirty = state.dirtyAgentIds.has(agent.id);
    if (dirty) agentCardHtmlCache.delete(card);
    let html = null;
    if (!card || !dirty) html = relay ? relayManagerCardHtml(agent) : agentManagerCardHtml(agent);
    if (html !== null && (!card || agentCardHtmlCache.get(card) !== html)) {
      template.innerHTML = html;
      const next = template.content.firstElementChild;
      if (card === cursor && card) cursor = next;
      if (card) card.replaceWith(next);
      card = next;
      agentCardHtmlCache.set(card, html);
    }
    if (card !== cursor) host.insertBefore(card, cursor);
    card.hidden = !relay && state.agentFilter === 'installed' && !agent.installed;
    cursor = card.nextElementSibling;
  }
  for (const card of existing.values()) card.remove();
}

function relayManagerCardHtml(a) {
  const rawId = a.id;
  const id = escapeHtml(rawId);
  const proto = normalizeProviderProtocol(a.protocol);
  const protoLabel = providerProtocolLabel(proto);
  const availCount = Array.isArray(a.availableModels) ? a.availableModels.length : 0;
  const effModel = (a.defaultModel || a.cliDefaultModel || '').trim();
  const { html, isCustomSelected } = buildAgentModelOptionsHtml(a, a.defaultModel, true, '使用目录默认模型');
  const needsModelWarn = !effModel && availCount === 0;
  const statusTone = needsModelWarn ? ' is-warn' : '';
  const statusBase = needsModelWarn
    ? `${a.modelDiscoveryStatus || '尚未获取模型目录'} · ⚠ 请先拉取或手动填写模型 ID`
    : `${a.modelDiscoveryStatus || '尚未获取模型目录'}${availCount > 0 ? ` (${availCount} 个模型)` : ''} · ${a.hasCustomApiKey ? '密钥已保存' : '未配置密钥'}`;
  const protoOpts = PROVIDER_PROTOCOLS.map((p) => selectOptionHtml(p.id, p.label, p.id === proto)).join('');

  return `<div class="agent-mgr-card" data-mgr-agent="${id}">
    <div class="relay-card-head">
      <div style="display:flex;align-items:center;gap:6px;flex-wrap:wrap;">
        <strong>${escapeHtml(a.name)}</strong>
        <span class="rc-desc">@${escapeHtml(a.handle)}</span>
        <span class="model-count-pill" data-mgr-proto-pill>${escapeHtml(protoLabel)}</span>
        ${availCount > 0 ? `<span class="model-count-pill">${availCount} 个模型</span>` : ''}
      </div>
      <div style="display:flex;gap:8px;align-items:center;">
        <label class="checkbox-row"><input type="checkbox" data-mgr-enabled ${a.enabled ? 'checked' : ''} />启用</label>
        ${a.hasCustomApiKey ? '<label class="checkbox-row"><input type="checkbox" data-mgr-clear-key />清除密钥</label>' : ''}
      </div>
    </div>
    <div class="rc-desc relay-card-status${statusTone}" data-relay-card-status="${id}" role="status">${escapeHtml(statusBase)} · ${escapeHtml(workspace.relayStatus(a.id))}</div>
    <div class="provider-compat-row" data-mgr-compat="${id}">${providerCompatRowHtml(proto)}</div>
    <div class="relay-grid" style="margin-bottom:8px;">
      <label class="relay-field">提供方名称
        <input class="input-compact" type="text" data-mgr-name value="${escapeHtml(a.name)}" placeholder="模型提供方名称" />
      </label>
      <label class="relay-field">协议格式
        <select class="select-full" data-mgr-protocol="${id}">${protoOpts}</select>
      </label>
      <label class="relay-field">@Handle 别名
        <input class="input-compact" type="text" data-mgr-handle value="${escapeHtml(a.handle)}" placeholder="英文、数字或连字符" />
      </label>
    </div>
    <div class="relay-grid">
      <label class="relay-field">API 端点地址
        <input class="input-compact" type="url" required data-mgr-baseurl value="${escapeHtml(a.customBaseUrl)}" />
      </label>
      <label class="relay-field">API Key
        <div class="relay-key-row">
          <input class="input-compact" type="password" autocomplete="off" data-mgr-apikey="${id}" placeholder="${a.hasCustomApiKey ? '留空保留现有密钥' : '填写该端点的密钥'}" />
          <button class="btn btn-ghost btn-xs input-eye-btn" data-mgr-toggle-key="${id}" title="显示 / 隐藏 API Key" type="button">👁</button>
        </div>
      </label>
      <label class="relay-field">默认模型
        <select class="select-full" data-mgr-model-select="${id}">${html}</select>
      </label>
    </div>
    <input class="input-compact" style="margin-top:6px;" aria-label="手动输入模型 ID" data-mgr-model="${id}" value="${escapeHtml(a.defaultModel || '')}" placeholder="填写模型 ID" ${isCustomSelected ? '' : 'hidden'} />
    <div class="agent-actions-bar">
      <button class="btn btn-secondary btn-xs ${state.dirtyAgentIds.has(rawId) ? 'agent-save-dirty' : ''}" data-mgr-save="${id}" type="button">${state.dirtyAgentIds.has(rawId) ? '保存配置 *' : '保存配置'}</button>
      <button class="btn btn-ghost btn-xs" data-mgr-refresh-models="${id}" type="button">🔄 拉取模型</button>
      <button class="btn btn-ghost btn-xs" data-mgr-test-relay="${id}" type="button">⚡ 测试连接</button>
      <button class="btn btn-danger btn-xs" data-mgr-del="${id}" type="button">删除</button>
    </div>
  </div>`;
}

function agentManagerCardHtml(a) {
    const id = escapeHtml(a.id);
    const hasOverride = !!(a.customBaseUrl || a.hasCustomApiKey || a.envVarNames?.length);
    const isDeepSeekHarness = a.id === 'deepseek-harness';
    const supportsLogin = a.supportsNativeLogin !== false;
    const installStateText = a.installed
      ? `已安装 (${escapeHtml(a.version || 'ready')})`
      : escapeHtml(a.statusMessage || '未安装');
    const urlLabel = a.baseUrlEnvVar ? `Base URL (${a.baseUrlEnvVar})` : '自定义 Base URL（可选）';
    const keyLabel = a.apiKeyEnvVar ? `API Key (${a.apiKeyEnvVar})` : 'API Key / Token（可选）';
    const availCount = Array.isArray(a.availableModels) ? a.availableModels.length : 0;
    const effectiveModel = modelDisplayName(a.defaultModel || a.cliDefaultModel, a);
    const usesPresetModels = isDeepSeekHarness && !a.availableModels?.some((m) => m.source === 'deepseek-harness-acp');
    const { html: modelOptsHtml, isCustomSelected } = buildAgentModelOptionsHtml(a, a.defaultModel || '', true);

    const mgrAvHtml = renderCliAvatarHtml({
      agentId: a.id,
      handle: a.handle,
      name: a.name,
      color: a.color,
      size: 22,
      circle: true,
      active: false
    });
    return `<div class="agent-mgr-card" data-mgr-agent="${id}">` +
      `<div style="display:flex;justify-content:space-between;align-items:flex-start;gap:8px;flex-wrap:wrap;">` +
        `<div style="min-width:0;flex:1;">` +
          `<div style="display:flex;align-items:center;flex-wrap:wrap;gap:6px;">` +
            mgrAvHtml +
            `<strong>${escapeHtml(a.name)}</strong>` +
            `<span style="color:var(--text-muted);font-size:12px;">(@${escapeHtml(a.handle)} · ${escapeHtml(a.driver)})</span>` +
            authBadgeHtml(a) +
            (availCount > 0 ? `<span class="model-count-pill">${availCount} 个${usesPresetModels ? '预设' : '可用'}模型</span>` : '') +
          `</div>` +
          `<div style="font-size:11.6px;color:var(--text-muted);margin-top:3px;">状态: ${installStateText}${effectiveModel ? ` · 当前模型: <code style="color:var(--text-secondary)">${escapeHtml(effectiveModel)}</code>` : ''}${a.modelDiscoveryStatus ? ` · 模型目录: ${escapeHtml(a.modelDiscoveryStatus)}` : ''}</div>` +
        `</div>` +
        `<div style="display:flex;gap:8px;align-items:center;">` +
          `<label class="checkbox-row"><input type="checkbox" data-mgr-enabled="${id}" ${a.enabled ? 'checked' : ''} />启用</label>` +
          (a.isCustom ? `<button class="btn btn-danger btn-xs" data-mgr-del="${id}" type="button">删除</button>` : '') +
        `</div>` +
      `</div>` +

      `<div class="agent-actions-bar">` +
        (!a.installed && a.installCommand
          ? `<button class="btn btn-primary btn-xs" data-mgr-install="${id}" title="${escapeHtml(a.installCommand)}" type="button">⬇ 一键安装 CLI</button>`
          : '') +
        (!a.installed && !a.installCommand && a.docsUrl
          ? `<button class="btn btn-secondary btn-xs" data-mgr-docs="${escapeHtml(a.docsUrl)}" type="button">↗ 查看官方安装指南</button>`
          : '') +
        (a.installed && supportsLogin
          ? `<button class="btn btn-secondary btn-xs" data-mgr-login="${id}" title="${escapeHtml(a.loginHint || '打开原生 CLI 登录，无反代')}" type="button">🔑 原生 CLI 登录</button>`
          : '') +
        (a.installed
          ? `<button class="btn btn-ghost btn-xs" data-mgr-refresh-auth="${id}" type="button">↻ ${supportsLogin ? '刷新登录态' : '检查凭据配置'}</button>`
          : '') +
        `<button class="btn btn-ghost btn-xs" data-mgr-refresh-models="${id}" title="${isDeepSeekHarness ? '重新读取 DeepSeek Harness ACP 的供应商和模型' : '重新读取本地配置 / CLI / Base URL 获取可用模型列表'}" type="button">↻ 刷新模型</button>` +
        (a.installed && a.installCommand
          ? `<button class="btn btn-ghost btn-xs" data-mgr-upgrade="${id}" type="button">↑ 更新版本</button>`
          : '') +
      `</div>` +

      `<div class="grid-2" style="margin-top:8px;">` +
        `<div class="input-with-btn">` +
          `<input class="input-compact" data-mgr-cmd="${id}" value="${escapeHtml(a.commandPath)}" placeholder="命令路径" />` +
          `<button class="btn btn-secondary btn-xs" data-mgr-pick-cmd="${id}" title="浏览选择 CLI 可执行文件" type="button">浏览</button>` +
        `</div>` +
        `<div class="agent-model-row">` +
          `<select class="select-full" data-mgr-model-select="${id}" title="从本 CLI 已发现的模型中选择">${modelOptsHtml}</select>` +
        `</div>` +
      `</div>` +
      `<input class="input-compact" style="margin-top:6px;" data-mgr-model="${id}" value="${escapeHtml(a.defaultModel || '')}" placeholder="输入自定义模型 ID（如 claude-sonnet-4-5 / deepseek-chat）" ${isCustomSelected ? '' : 'hidden'} />` +

      `<details class="agent-custom-model-box" ${hasOverride || (isDeepSeekHarness && a.authStatus === 'logged_out') ? 'open' : ''}>` +
        `<summary>免登录直连 · 自定义模型 / API Key / 环境变量（零反代直接传给原版 CLI）</summary>` +
        `<div class="agent-override-note">${isDeepSeekHarness ? escapeHtml(a.loginHint || '') : '不登录供应商账号时，填写下方配置保存即可直接以环境变量注入给原生 CLI（若填写了 Base URL 会尝试自动拉取 /models）。'}</div>` +
        `<div class="grid-2">` +
          `<input class="input-compact" data-mgr-baseurl="${id}" value="${escapeHtml(a.customBaseUrl || '')}" placeholder="${escapeHtml(urlLabel)}" />` +
          `<div class="input-with-btn">` +
            `<input class="input-compact" type="password" data-mgr-apikey="${id}" value="" placeholder="${escapeHtml(a.hasCustomApiKey ? '已保存，留空保留原密钥' : keyLabel)}" />${a.hasCustomApiKey ? `<label><input type="checkbox" data-mgr-clear-key="${id}">清除密钥</label>` : ''} ` +
            `<button class="btn btn-ghost btn-xs input-eye-btn" data-mgr-toggle-key="${id}" title="显示 / 隐藏 API Key" type="button">👁</button>` +
          `</div>` +
        `</div>` +
        `<textarea class="textarea-compact" rows="2" style="margin-top:6px;font-family:var(--font-mono);font-size:11.5px;" data-mgr-env="${id}" placeholder="每行填写 KEY=VALUE。已保存的变量留空保留原值，删除整行可移除。">${escapeHtml((a.envVarNames || []).map(k => k + '=').join('\n'))}</textarea>` +
      `</details>` +

      `<div style="margin-top:7px;display:flex;justify-content:flex-end;">` +
        `<button class="btn btn-secondary btn-xs ${state.dirtyAgentIds.has(a.id) ? 'agent-save-dirty' : ''}" data-mgr-save="${id}" type="button">${state.dirtyAgentIds.has(a.id) ? '保存配置 *' : '保存配置'}</button>` +
      `</div>` +
    `</div>`;
}

async function saveAgentCardConfig(id, { reloadAfter = true } = {}) {
  const existing = state.agents.find((a) => a.id === id);
  if (!existing) return;
  const card = document.querySelector(`[data-mgr-agent="${CSS.escape(id)}"]`);
  const cmdEl = card?.querySelector('[data-mgr-cmd]');
  if (!card) return;
  const isRelay = isModelProvider(existing);
  const endpoint = card.querySelector('[data-mgr-baseurl]');
  const key = card.querySelector('[data-mgr-apikey]');
  if (isRelay && !endpoint.reportValidity()) throw new Error('请输入有效的 API 端点地址。');
  if (isRelay && endpoint.value.trim() !== existing.customBaseUrl && existing.hasCustomApiKey && !key.value.trim() && !card.querySelector('[data-mgr-clear-key]')?.checked) {
    key.focus();
    throw new Error('更改端点时，请填写新端点的 API Key，或勾选清除密钥。');
  }
  const field = (sel) => card.querySelector(sel);
  const readFields = () => ({
    name: isRelay ? (field('[data-mgr-name]')?.value.trim() || existing.name) : existing.name,
    handle: isRelay ? (field('[data-mgr-handle]')?.value.trim().replace(/^@/, '') || existing.handle) : existing.handle,
    driver: existing.driver,
    protocol: isRelay ? (field('[data-mgr-protocol]')?.value || existing.protocol || 'openai-completions') : null,
    commandPath: cmdEl?.value.trim() || '',
    defaultModel: field('[data-mgr-model]').value.trim(),
    enabled: field('[data-mgr-enabled]').checked,
    customBaseUrl: endpoint.value.trim(),
    customApiKey: field('[data-mgr-clear-key]')?.checked ? '' : (key.value.trim() || null),
    envVars: isRelay ? null : parseEnvLines(field('[data-mgr-env]').value)
  });
  const submitted = readFields();
  const body = JSON.stringify(submitted);
  const updated = await api(`/api/agents/${encodeURIComponent(id)}`, { method: 'PUT', body });
  if (isRelay && (submitted.customApiKey !== null || existing.customBaseUrl !== updated.customBaseUrl ||
      existing.protocol !== updated.protocol || existing.defaultModel !== updated.defaultModel ||
      (!updated.defaultModel && existing.cliDefaultModel !== updated.cliDefaultModel))) {
    workspace.updateRelay(id, null);
  }
  agentCardHtmlCache.delete(card);
  if (card.isConnected && body === JSON.stringify(readFields())) state.dirtyAgentIds.delete(id);
  const position = state.agents.findIndex(a => a.id === id);
  if (position >= 0) state.agents[position] = updated;
  if (reloadAfter) {
    await loadAgents();
    renderAgentManagerList();
    if (state.detail) renderActiveConversation();
  }
}

let activeConfirmResolve = null;

function resolveConfirmDialog(result) {
  const modal = $('modalConfirm');
  if (modal) modal.hidden = true;
  const resolve = activeConfirmResolve;
  activeConfirmResolve = null;
  if (resolve) resolve(!!result);
}

function showConfirmDialog({
  title = '确认操作',
  message = '',
  detail = '',
  detailMono = false,
  confirmText = '确定',
  cancelText = '取消',
  danger = false
} = {}) {
  if (activeConfirmResolve) resolveConfirmDialog(false);
  const modal = $('modalConfirm');
  if (!modal) return Promise.resolve(false);
  const iconEl = $('confirmModalIcon');
  const titleEl = $('modalConfirmTitle');
  const msgEl = $('confirmModalMessage');
  const detailEl = $('confirmModalDetail');
  const cancelBtn = $('btnConfirmCancel');
  const okBtn = $('btnConfirmOk');
  if (iconEl) {
    iconEl.textContent = danger ? '!' : '?';
    iconEl.classList.toggle('is-danger', !!danger);
  }
  if (titleEl) titleEl.textContent = title;
  if (msgEl) msgEl.textContent = message;
  if (detailEl) {
    const hasDetail = !!String(detail || '').trim();
    detailEl.hidden = !hasDetail;
    detailEl.textContent = hasDetail ? String(detail) : '';
    detailEl.classList.toggle('is-mono', !!detailMono);
  }
  if (cancelBtn) cancelBtn.textContent = cancelText;
  if (okBtn) {
    okBtn.textContent = confirmText;
    okBtn.className = danger ? 'btn btn-danger' : 'btn btn-primary';
  }
  modal.hidden = false;
  requestAnimationFrame(() => {
    (danger ? cancelBtn : okBtn)?.focus({ preventScroll: true });
  });
  return new Promise((resolve) => {
    activeConfirmResolve = resolve;
  });
}

async function confirmDiscardAgentEdits() {
  if (state.dirtyAgentIds.size === 0) return true;
  return await showConfirmDialog({
    title: '放弃未保存的修改',
    message: `有 ${state.dirtyAgentIds.size} 个智能体的配置修改尚未保存，确定放弃并关闭吗？`,
    detail: '如需保留修改，请取消后点击右下角「保存设置」一并保存。',
    confirmText: '放弃修改',
    cancelText: '继续编辑',
    danger: true
  });
}

async function runCliInstallStream(agentId, upgrade = false) {
  const existing = state.agents.find((a) => a.id === agentId);
  const consoleBox = $('agentInstallConsole');
  const logEl = $('agentInstallLog');
  consoleBox.hidden = false;
  $('agentInstallTitle').textContent = `${upgrade ? '正在更新' : '正在一键安装'} ${existing?.name || agentId}（官方命令直装）…`;
  $('btnCancelInstall').hidden = false;
  logEl.textContent = '';

  state.installAbortCtrl?.abort();
  const ctrl = new AbortController();
  state.installAbortCtrl = ctrl;

  try {
    const res = await fetch(`/api/agents/${encodeURIComponent(agentId)}/install?upgrade=${upgrade ? 'true' : 'false'}`, {
      method: 'POST',
      signal: ctrl.signal
    });
    if (!res.ok || !res.body) {
      logEl.textContent += `请求失败 (${res.status})\n`;
      return;
    }
    const reader = res.body.getReader();
    const decoder = new TextDecoder();
    let buffer = '';
    while (true) {
      const { value, done } = await reader.read();
      if (done) break;
      buffer += decoder.decode(value, { stream: true });
      const lines = buffer.split('\n');
      buffer = lines.pop() || '';
      for (const raw of lines) {
        if (!raw.trim()) continue;
        try {
          const evt = JSON.parse(raw);
          if (evt.type === 'log') {
            logEl.textContent += `${evt.text}\n`;
            logEl.scrollTop = logEl.scrollHeight;
          } else if (evt.type === 'done') {
            $('agentInstallTitle').textContent = evt.ok ? `安装/更新成功：${existing?.name || agentId}` : `安装未完成：${evt.message}`;
            showToast(evt.message, evt.ok ? 'info' : 'error');
          }
        } catch {}
      }
    }
    if (state.installAbortCtrl === ctrl) {
      await loadAgents();
      renderAgentManagerList();
    }
  } catch (err) {
    if (err?.name === 'AbortError') {
      logEl.textContent += '\n[已手动中止安装]\n';
    } else {
      logEl.textContent += `\n[错误] ${err?.message || err}\n`;
    }
  } finally {
    if (state.installAbortCtrl === ctrl) {
      $('btnCancelInstall').hidden = true;
      state.installAbortCtrl = null;
    }
  }
}

function readSettingsForm(traceSettings = thinkingTrace.readSettings()) {
  const interval = Number($('settingUpdateCheckInterval').value);
  const form = {
    ...traceSettings,
    closeAction: document.querySelector('input[name="settingCloseAction"]:checked')?.value || 'ask',
    permissionPolicy: document.querySelector('input[name="settingPermPolicy"]:checked')?.value || 'auto',
    startupView: $('settingStartupView').value,
    defaultWorkspace: $('settingDefaultWorkspace').value.trim(),
    defaultGroupMode: $('settingDefaultMode').value,
    defaultMaxAutoHops: Number($('settingDefaultHops').value),
    maxReworkLoops: Number($('settingMaxReworkLoops').value),
    agentFailover: failoverSettings.read(),
    updateCheckIntervalSeconds: interval > 0 ? Math.max(5, Math.min(604800, Math.floor(interval))) : 0
  };
  for (const [key, id] of Object.entries(settingCheckboxes)) form[key] = $(id).checked;
  return form;
}

async function saveSettingsFromModal() {
  const opened = initialSettingsForm;
  if (state.dirtyAgentIds.size > 0) {
    const dirtyList = [...state.dirtyAgentIds];
    for (const id of dirtyList) {
      if (opened !== initialSettingsForm) return;
      await saveAgentCardConfig(id, { reloadAfter: false });
    }
    await loadAgents();
    if (state.detail) renderActiveConversation();
  }

  if (opened !== initialSettingsForm) return;
  const traceSettings = thinkingTrace.readSettings();
  const form = readSettingsForm(traceSettings);
  const changes = Object.fromEntries(Object.entries(form)
    .filter(([key, value]) => !sameSnapshot(opened[key], value)));
  if (Object.keys(changes).length) await persistSettings(changes);
  if (Object.keys(traceSettings).some(key => Object.hasOwn(changes, key))) thinkingTrace.settingsChanged();
  scheduleAutoUpdateCheck({ immediateInitial: false });
  if (changes.defaultWorkspace) state.heroWorkspace = changes.defaultWorkspace;
  state.heroMode = state.settings.defaultGroupMode || 'mention';
  applyAppearanceSettings();
  if (!$('heroView').hidden) renderHeroState();
  else if (state.draftRoom) renderDraftRoom();
  else if (state.detail) renderActiveConversation();
  if (opened !== initialSettingsForm) return;
  initialSettingsForm = form;
  if (state.dirtyAgentIds.size || !sameSnapshot(form, readSettingsForm())) {
    showToast('保存期间有新的编辑，请再次保存');
    return;
  }
  $('modalSettings').hidden = true;
  showToast('设置已保存');
}

// ---- Extended Features (#1 Rules, #4 Recipes & Presets, #6 Worktree Audit, #7 Search & Export, #8 Preview) ----

async function openRulesModal() {
  const ws = currentWorkspacePath();
  const data = await api(`/api/workspace/rules?workspacePath=${encodeURIComponent(ws)}`);
  if (currentWorkspacePath() !== ws) return;
  state.rulesCache = {
    workspacePath: data.workspacePath,
    detectedFiles: data.detectedFiles || [],
    chorusMdContent: data.chorusMdContent || '',
    agentsMdContent: data.agentsMdContent || ''
  };
  $('rulesWorkspaceLabel').textContent = `当前工作区：${data.workspacePath || '未指定目录'}`;
  renderRuleBadges();
  $('rulesAutoInjectChk').checked = data.autoInjectProjectRules !== false;
  state.activeRuleFile = 'CHORUS.md';
  $('btnRulesTabChorus').classList.add('active');
  $('btnRulesTabAgents').classList.remove('active');
  $('rulesEditor').value = state.rulesCache.chorusMdContent;
  $('modalRules').hidden = false;
}

function renderRuleBadges() {
  const files = state.rulesCache.detectedFiles;
  $('rulesDetectedBadges').innerHTML = files.length
    ? files.map(f => `<span class="recipe-cat-badge">${escapeHtml(f.fileName)} (${f.sizeBytes}B)</span>`).join('')
    : '<span class="rc-desc">暂未检测到项目规则文件</span>';
}

function switchRuleFileTab(fileName) {
  if (state.activeRuleFile === 'CHORUS.md') {
    state.rulesCache.chorusMdContent = $('rulesEditor').value;
  } else {
    state.rulesCache.agentsMdContent = $('rulesEditor').value;
  }
  state.activeRuleFile = fileName;
  $('btnRulesTabChorus').classList.toggle('active', fileName === 'CHORUS.md');
  $('btnRulesTabAgents').classList.toggle('active', fileName === 'AGENTS.md');
  $('rulesEditor').value = fileName === 'CHORUS.md'
    ? state.rulesCache.chorusMdContent
    : state.rulesCache.agentsMdContent;
}

async function saveActiveRuleFile() {
  const cache = state.rulesCache;
  const ws = cache.workspacePath;
  const fileName = state.activeRuleFile;
  if (!ws) {
    showToast('请先选择或配置项目工作区目录', 'error');
    return;
  }
  const content = $('rulesEditor').value;
  const wantInject = $('rulesAutoInjectChk').checked;
  const saved = await api('/api/workspace/rules', {
    method: 'PUT',
    body: JSON.stringify({ workspacePath: ws, fileName, content })
  });
  if (state.settings.autoInjectProjectRules !== wantInject) {
    await persistSettings({ autoInjectProjectRules: wantInject });
  }
  showToast(`已保存 ${fileName}`);
  if (state.rulesCache === cache) {
    cache.detectedFiles = [...cache.detectedFiles.filter(f => f.fileName !== fileName), saved];
    renderRuleBadges();
  }
}

async function loadRecipes() {
  state.recipes = await api('/api/prompts');
}

function resetRecipeForm() {
  state.editingRecipeId = null;
  $('recipeTitleInput').value = '';
  $('recipeCategoryInput').value = '';
  $('recipeContentInput').value = '';
}

function renderPromptRecipesList() {
  const q = ($('promptSearchInput').value || '').trim().toLowerCase();
  const filtered = state.recipes.filter((r) =>
    !q || r.title.toLowerCase().includes(q) || (r.category || '').toLowerCase().includes(q) || r.content.toLowerCase().includes(q)
  );
  if (filtered.length === 0) {
    $('promptRecipesList').innerHTML = emptyStateHtml('暂无匹配的 Prompt 配方，可在下方新建。', 'padding:12px 0;');
    return;
  }
  $('promptRecipesList').innerHTML = filtered.map((r) =>
    `<div class="recipe-card">` +
      `<div class="recipe-card-head">` +
        `<div><strong>${escapeHtml(r.title)}</strong> <span class="recipe-cat-badge">${escapeHtml(r.category || '通用')}</span></div>` +
        `<div style="display:flex;gap:5px;">` +
          `<button class="btn btn-primary btn-xs" data-insert-recipe="${escapeHtml(r.id)}" type="button">插入</button>` +
          `<button class="btn btn-secondary btn-xs" data-edit-recipe="${escapeHtml(r.id)}" type="button">编辑</button>` +
          `<button class="btn btn-danger btn-xs" data-del-recipe="${escapeHtml(r.id)}" type="button">删除</button>` +
        `</div>` +
      `</div>` +
      `<div class="recipe-preview">${escapeHtml(r.content)}</div>` +
    `</div>`
  ).join('');
}

async function openPromptsModal() {
  await loadRecipes();
  resetRecipeForm();
  renderPromptRecipesList();
  $('modalPrompts').hidden = false;
}

async function savePromptRecipe() {
  const title = $('recipeTitleInput').value.trim();
  const category = $('recipeCategoryInput').value.trim() || '通用';
  const content = $('recipeContentInput').value.trim();
  if (!title || !content) {
    showToast('请填写配方名称与内容', 'error');
    return;
  }
  if (state.editingRecipeId) {
    await api(`/api/prompts/${encodeURIComponent(state.editingRecipeId)}`, {
      method: 'PUT',
      body: JSON.stringify({ title, category, content })
    });
  } else {
    await postJson('/api/prompts', { title, category, content });
  }
  await loadRecipes();
  resetRecipeForm();
  renderPromptRecipesList();
  showToast('Prompt 配方已保存');
}

async function exportLibraryJson() {
  const data = await api('/api/library/export');
  const blob = new Blob([JSON.stringify(data, null, 2)], { type: 'application/json' });
  const url = URL.createObjectURL(blob);
  const a = document.createElement('a');
  a.href = url;
  a.download = `choruscode-library-${new Date().toISOString().slice(0, 10)}.json`;
  document.body.appendChild(a);
  a.click();
  a.remove();
  URL.revokeObjectURL(url);
  showToast('已导出配方与模板库 JSON');
}

async function importLibraryJson(file) {
  if (!file) return;
  const text = await file.text();
  const parsed = JSON.parse(text);
  const res = await postJson('/api/library/import', parsed);
  state.presets = await api('/api/presets');
  await loadRecipes();
  renderPromptRecipesList();
  showToast(`已导入 ${res.promptCount} 条配方、${res.presetCount} 个团队模板`);
}

async function savePresetFromCreateModal() {
  const name = $('createTitle').value.trim() || '自定义团队';
  const roles = collectRoleSlotsFrom($('createMembersPicker'), 'create').filter((r) => r.agentId);
  if (roles.length === 0) {
    showToast('请至少配置一位智能体后再保存团队', 'error');
    return;
  }
  await postJson('/api/presets', {
    name,
    description: `${roles.length} 位成员 · ${MODE_LABELS[$('createGroupMode').value] || '自定义'}`,
    groupMode: $('createGroupMode').value,
    maxAutoHops: Number($('createMaxHops').value),
    requireStageApproval: !!$('createStageApproval')?.checked,
    useWorktree: $('createUseWorktree').checked,
    roles
  });
  await loadPresets();
  renderCreatePresets();
  showToast(`已保存团队「${name}」`);
}

async function deleteCustomPreset(id) {
  await api(`/api/presets/${encodeURIComponent(id)}`, { method: 'DELETE' });
  await loadPresets();
  renderCreatePresets();
  showToast('已删除自定义团队');
}

// ---- Teams Manager (Separate Teams from Group Chats, Editable Built-In + Multi-Role) ----

let isDuplicatingTeam = false;
let isSavingTeam = false;
let teamsModalRequest = 0;
let teamEditorEditVersion = 0;

function syncTeamEditorStateUI() {
  const titleEl = $('teamEditorTitle');
  const statusEl = $('teamEditorStatus');
  const hintEl = $('teamEditorHint');
  const saveBtn = $('btnSaveTeam');
  const resetBtn = $('btnResetTeamForm');
  const isEditingExisting = !!state.editingTeamId;
  const isDirty = !!state.teamEditorDirty;

  if (titleEl) {
    titleEl.textContent = isEditingExisting ? '团队配置编辑' : '新建团队配置';
  }
  if (statusEl) {
    if (isDirty) {
      statusEl.hidden = false;
      statusEl.textContent = '有未保存修改';
      statusEl.className = 'team-editor-status is-dirty';
    } else if (!isEditingExisting) {
      statusEl.hidden = false;
      statusEl.textContent = '未创建';
      statusEl.className = 'team-editor-status is-new';
    } else {
      statusEl.hidden = true;
    }
  }
  if (hintEl) {
    if (!isEditingExisting) {
      hintEl.textContent = '填写名称与角色后点击「保存新团队」';
    } else if (isDirty) {
      hintEl.textContent = '当前有未保存修改，记得保存生效';
    } else {
      hintEl.textContent = '修改任意项后点击保存生效';
    }
  }
  if (saveBtn) {
    saveBtn.textContent = isEditingExisting ? '保存团队' : '保存新团队';
    saveBtn.classList.toggle('agent-save-dirty', isDirty);
  }
  if (resetBtn) {
    resetBtn.disabled = isEditingExisting && !isDirty;
  }
}

function setTeamEditorDirty(dirty) {
  if (dirty) teamEditorEditVersion++;
  state.teamEditorDirty = !!dirty;
  syncTeamEditorStateUI();
}

function buildUniqueTeamCopyName(sourceName) {
  const base = String(sourceName || '')
    .trim()
    .replace(/(?:\s*[(（]副本(?:\s*\d+)?[)）])+$/g, '')
    .trim() || '未命名团队';
  const existing = new Set((state.presets || []).map((t) => String(t.name || '').trim().toLowerCase()));
  let candidate = `${base} (副本)`;
  let n = 2;
  while (existing.has(candidate.toLowerCase())) {
    candidate = `${base} (副本 ${n++})`;
  }
  return candidate;
}

function scrollTeamCardIntoView(teamId, { flash = false } = {}) {
  const listEl = $('teamsManagerList');
  if (!listEl || !teamId) return;
  const card = [...listEl.querySelectorAll('[data-team-select]')].find((el) => el.dataset.teamSelect === teamId);
  if (!card) return;
  card.scrollIntoView({ block: 'nearest', behavior: 'smooth' });
  if (flash) {
    card.classList.remove('just-duplicated');
    void card.offsetWidth;
    card.classList.add('just-duplicated');
    setTimeout(() => card.classList.remove('just-duplicated'), 1500);
  }
}

async function duplicateTeamPreset(teamId, triggerBtn = null) {
  if (isDuplicatingTeam) return;
  if (!(await confirmDiscardTeamEdits())) return;
  const t = state.presets.find((x) => x.id === teamId);
  if (!t) return;

  isDuplicatingTeam = true;
  const prevText = triggerBtn ? triggerBtn.textContent : '';
  if (triggerBtn) {
    triggerBtn.disabled = true;
    triggerBtn.textContent = '复制中…';
  }
  try {
    const roles = (t.roles || []).map((r) => ({
      roleKey: r.roleKey || resolveBuiltInRole(r)?.key || '',
      roleTitle: r.roleTitle || '',
      handle: r.handle || '',
      agentId: r.agentId || '',
      modelOverride: r.modelOverride || '',
      rolePrompt: r.rolePrompt || '',
      isModerator: !!r.isModerator
    }));
    const payload = {
      name: buildUniqueTeamCopyName(t.name),
      description: t.description || '',
      groupMode: t.groupMode || 'mention',
      maxAutoHops: Number(t.maxAutoHops ?? 3),
      requireStageApproval: !!t.requireStageApproval,
      useWorktree: !!t.useWorktree,
      roles
    };
    const created = await postJson('/api/presets', payload);
    await loadPresets();
    const newTeam = created?.id ? (state.presets.find((x) => x.id === created.id) || created) : null;
    if (!newTeam) throw new Error('服务未返回新团队数据');
    loadTeamIntoEditor(newTeam, false);
    scrollTeamCardIntoView(newTeam.id, { flash: true });
    const nameEl = $('teamEditName');
    if (nameEl) {
      nameEl.focus();
      nameEl.select();
    }
    showToast(`已复制为新团队「${newTeam.name}」，可直接重命名或调整配置`);
  } catch (err) {
    if (!err?.reported) {
      showToast(`复制团队失败：${err?.message || err}`, 'error');
    }
  } finally {
    isDuplicatingTeam = false;
    if (triggerBtn?.isConnected) {
      triggerBtn.disabled = false;
      triggerBtn.textContent = prevText || '复制';
    }
  }
}

async function openTeamsModal(selectTeamId = null) {
  const request = ++teamsModalRequest;
  if (state.teamEditorDirty && !(await confirmDiscardTeamEdits())) return;
  if (request !== teamsModalRequest) return;
  await loadPresets();
  if (request !== teamsModalRequest) return;
  if (selectTeamId) {
    const team = state.presets.find((t) => t.id === selectTeamId);
    if (team) loadTeamIntoEditor(team, false);
    else resetTeamEditor();
  } else if (state.presets.length > 0) {
    loadTeamIntoEditor(state.presets[0], false);
  } else {
    resetTeamEditor();
  }
  $('modalTeams').hidden = false;
  if (state.editingTeamId) scrollTeamCardIntoView(state.editingTeamId);
}

async function confirmDiscardTeamEdits() {
  if (!state.teamEditorDirty) return true;
  return await showConfirmDialog({
    title: '放弃未保存的团队修改',
    message: '当前团队有未保存的修改，确定放弃并切换吗？',
    confirmText: '放弃修改',
    cancelText: '继续编辑',
    danger: true
  });
}

function renderTeamsManagerList() {
  const listEl = $('teamsManagerList');
  const countEl = $('teamsCountBadge');
  const presets = Array.isArray(state.presets) ? state.presets : [];
  const total = presets.length;
  if (countEl) {
    countEl.textContent = `${total}`;
    countEl.hidden = total === 0;
  }
  if (!listEl) return;
  if (total === 0) {
    listEl.innerHTML = emptyStateHtml('暂无团队，可在右侧新建。', 'padding:10px 0;');
    return;
  }
  listEl.innerHTML = presets.map((t) => {
    const isEditing = state.editingTeamId === t.id;
    const isBuiltIn = !!t.isBuiltIn || !t.isCustom;
    const badge = isBuiltIn
      ? `<span class="recipe-cat-badge">${t.isOverridden ? '内置 · 已修改' : '内置'}</span>`
      : '<span class="recipe-cat-badge">自定义</span>';
    const meta = `${MODE_LABELS[t.groupMode] || t.groupMode} · ${describeHopLimit(t.maxAutoHops ?? 3)} · ${(t.roles || []).length}个角色${t.useWorktree ? ' · Worktree' : ''}`;
    const desc = t.description || meta;
    return `<div class="team-mgr-card ${isEditing ? 'active' : ''}" data-team-select="${escapeHtml(t.id)}">` +
      `<div class="team-mgr-card-head">` +
        `<strong class="team-mgr-card-title">${escapeHtml(t.name)}</strong>${badge}` +
      `</div>` +
      `<div class="team-mgr-card-desc" title="${escapeHtml(desc)}">${escapeHtml(desc)}</div>` +
      `<div class="team-mgr-card-meta">${escapeHtml(meta)}</div>` +
      `<div class="team-mgr-card-actions">` +
        `<button class="btn btn-primary btn-xs" data-team-launch="${escapeHtml(t.id)}" type="button">▶ 开聊</button>` +
        `<button class="btn btn-ghost btn-xs" data-team-clone="${escapeHtml(t.id)}" type="button">复制</button>` +
        (isBuiltIn && t.isOverridden
          ? `<button class="btn btn-ghost btn-xs" data-team-reset="${escapeHtml(t.id)}" type="button">恢复默认</button>`
          : '') +
        (!isBuiltIn
          ? `<button class="btn btn-danger btn-xs" data-team-del="${escapeHtml(t.id)}" type="button">删除</button>`
          : '') +
      `</div>` +
    `</div>`;
  }).join('');
}

function renderTeamMembersEditor(roles = []) {
  renderRoleSlotsInto($('teamMembersEditor'), 'team', roles, { allowAutoAgent: true });
}

function fillTeamEditorForm(fields, roles, editingId, dirty) {
  state.editingTeamId = editingId;
  $('teamEditName').value = fields.name || '';
  $('teamEditDesc').value = fields.description || '';
  $('teamEditMode').value = fields.groupMode || 'mention';
  $('teamEditWorktree').checked = !!fields.useWorktree;
  if ($('teamEditStageApproval')) $('teamEditStageApproval').checked = !!fields.requireStageApproval;
  syncCustomSelect($('teamEditMode'));
  setHopLimitSelectValue($('teamEditHops'), fields.maxAutoHops ?? 3);
  renderTeamMembersEditor(roles);
  setTeamEditorDirty(dirty);
  const scrollEl = $('teamEditorScroll');
  if (scrollEl) scrollEl.scrollTop = 0;
  renderTeamsManagerList();
}

function resetTeamEditor() {
  fillTeamEditorForm({
    name: '',
    description: '',
    groupMode: state.settings.defaultGroupMode || 'mention',
    useWorktree: state.settings.defaultUseWorktree,
    requireStageApproval: state.settings.defaultRequireStageApproval,
    maxAutoHops: state.settings.defaultMaxAutoHops ?? 3
  }, [], null, false);
}

function loadTeamIntoEditor(team, cloneAsNew = false) {
  fillTeamEditorForm({
    name: cloneAsNew ? buildUniqueTeamCopyName(team.name) : team.name,
    description: team.description || '',
    groupMode: team.groupMode || 'mention',
    useWorktree: team.useWorktree,
    requireStageApproval: team.requireStageApproval,
    maxAutoHops: team.maxAutoHops ?? 3
  }, team.roles || [], cloneAsNew ? null : team.id, !!cloneAsNew);
}

async function saveTeamFromEditor() {
  if (isSavingTeam) return;
  const name = $('teamEditName').value.trim();
  if (!name) { showToast('请填写团队名称', 'error'); return; }
  const roles = collectRoleSlotsFrom($('teamMembersEditor'), 'team');
  if (roles.length === 0) { showToast('请至少保留一个角色', 'error'); return; }

  const payload = {
    name,
    description: $('teamEditDesc').value.trim() || `${roles.length} 个角色 · ${MODE_LABELS[$('teamEditMode').value] || '协同'}`,
    groupMode: $('teamEditMode').value,
    maxAutoHops: Number($('teamEditHops').value ?? 3),
    requireStageApproval: !!$('teamEditStageApproval')?.checked,
    useWorktree: $('teamEditWorktree').checked,
    roles
  };

  isSavingTeam = true;
  const editVersion = teamEditorEditVersion;
  const saveBtn = $('btnSaveTeam');
  if (saveBtn) saveBtn.disabled = true;
  try {
    const saved = state.editingTeamId
      ? await api(`/api/presets/${encodeURIComponent(state.editingTeamId)}`, { method: 'PUT', body: JSON.stringify(payload) })
      : await postJson('/api/presets', payload);
    if (!saved?.id) throw new Error('服务未返回已保存的团队数据');

    await loadPresets();
    state.editingTeamId = saved.id;
    const hasNewerEdits = teamEditorEditVersion !== editVersion;
    setTeamEditorDirty(hasNewerEdits);
    renderTeamsManagerList();
    scrollTeamCardIntoView(saved.id);
    showToast(hasNewerEdits ? '团队已保存，保存期间的新修改仍待保存' : `团队「${saved.name || name}」已保存`);
  } catch (error) {
    if (!error?.reported) showToast(`保存团队失败：${error?.message || error}`, 'error');
  } finally {
    isSavingTeam = false;
    if (saveBtn) saveBtn.disabled = false;
  }
}

function resolveUniqueHandle(usedHandles, desired, fallback) {
  const clean = cleanSlotHandleBase(desired, fallback || 'agent');
  let candidate = clean;
  let suffix = 2;
  while (usedHandles.has(candidate.toLowerCase())) {
    candidate = `${clean}-${suffix++}`;
  }
  usedHandles.add(candidate.toLowerCase());
  return candidate;
}

function openTeamDraftRoom(teamId, { fromHero = false, preferredWorkspace = null } = {}) {
  const team = state.presets.find((t) => t.id === teamId);
  if (!team) { showToast('未找到指定团队', 'error'); return; }
  const usable = requireExecutableAgents();
  if (!usable) return;

  const defaultPath = state.heroWorkspace || state.settings.defaultWorkspace;
  const path = String(preferredWorkspace || '').trim() || (fromHero ? defaultPath : currentWorkspacePath());
  $('modalTeams').hidden = true;
  startDraft({
    kind: 'group',
    teamId: team.id,
    teamName: team.name,
    title: team.name,
    description: team.description || '',
    groupMode: team.groupMode || 'mention',
    maxAutoHops: team.maxAutoHops ?? 3,
    requireStageApproval: !!team.requireStageApproval,
    workspacePath: path || defaultPath,
    useWorktree: !!team.useWorktree,
    members: draftRoles(team.roles || [], usable)
  });
}

let worktreeScan = 0;
async function openWorktreesModal() {
  const ws = currentWorkspacePath();
  const scan = ++worktreeScan;
  worktreePreview = [];
  $('btnPruneOrphanWts').disabled = true;
  $('modalWorktrees').hidden = false;
  $('wtAuditSummary').textContent = '正在扫描 Git Worktree 与跨分支文件冲突…';
  $('wtConflictsBox').hidden = true;
  $('wtAuditList').innerHTML = '';
  const data = await api(`/api/git/worktrees/audit?workspacePath=${encodeURIComponent(ws)}`);
  if (scan === worktreeScan && currentWorkspacePath() === ws && !$('modalWorktrees').hidden)
    renderWorktreeAudit(data);
}

let worktreePreview = [];
function renderWorktreeAudit(data) {
  worktreePreview = (data.worktrees || []).filter(w => w.canCleanup).map(w => w.path);
  $('btnPruneOrphanWts').disabled = worktreePreview.length === 0;
  if (!data.isGitRepo) {
    $('wtAuditSummary').textContent = `当前目录 (${data.workspacePath || '未选择'}) 不是 Git 仓库。`;
    $('wtConflictsBox').hidden = true;
    $('wtAuditList').innerHTML = '';
    return;
  }
  const wts = data.worktrees || [];
  const conflicts = data.conflicts || [];
  const orphanCount = worktreePreview.length;
  $('wtAuditSummary').textContent = `仓库：${data.workspacePath} · 共 ${wts.length} 个 Worktree（孤立可清理 ${orphanCount} 个）`;

  if (conflicts.length > 0) {
    $('wtConflictsBox').hidden = false;
    $('wtConflictsBox').className = 'wt-conflict-banner';
    $('wtConflictsBox').innerHTML =
      `<strong>⚠️ 检测到 ${conflicts.length} 个文件存在跨 Worktree 并发改动冲突风险：</strong>` +
      `<div style="margin-top:5px;display:flex;flex-direction:column;gap:3px;">` +
      conflicts.slice(0, 10).map((c) => `<div><code>${escapeHtml(c.filePath)}</code> → ${c.branches.map(escapeHtml).join(' / ')}</div>`).join('') +
      `</div>`;
  } else {
    $('wtConflictsBox').hidden = true;
  }

  $('wtAuditList').innerHTML = wts.map((w) =>
    `<div class="wt-audit-card">` +
      `<div style="min-width:0;flex:1;">` +
        `<div style="font-size:13px;font-weight:600;">` +
          `${escapeHtml(w.branch || '(detached)')}` +
          (w.isMain ? `<span class="wt-badge">主工作区</span>` : '') +
          (w.isOrphan ? `<span class="wt-badge orphan">孤立无关联会话</span>` : '') +
          (w.isMerged && !w.isMain ? `<span class="wt-badge merged">已合并</span>` : '') +
        `</div>` +
        `<div class="rc-desc" style="word-break:break-all;">${escapeHtml(w.path)} · 改动 ${w.changedFiles.length} 个文件 · 约 ${w.sizeMb} MB${w.conversationTitle ? ` · 关联：${escapeHtml(w.conversationTitle)}` : ''}</div>` +
      `</div>` +
      `<div style="display:flex;gap:6px;flex-shrink:0;">` +
        (w.conversationId ? `<button class="btn btn-secondary btn-xs" data-wt-jump="${escapeHtml(w.conversationId)}" type="button">跳转</button>` : '') +
        (w.canCleanup ? `<button class="btn btn-danger btn-xs" data-wt-clean="${escapeHtml(w.path)}" data-wt-branch="${escapeHtml(w.branch || '')}" type="button">清理</button>` : '') +
      `</div>` +
    `</div>`
  ).join('');
}

async function cleanupSingleWorktree(wtPath, branchName) {
  const ws = currentWorkspacePath();
  const res = await postJson('/api/git/worktrees/cleanup', { workspacePath: ws, worktreePath: wtPath, branchName, deleteBranch: true });
  showToast(res.message || '清理完成');
  if (!$('modalWorktrees').hidden && currentWorkspacePath() === ws) await openWorktreesModal();
}

async function pruneOrphanWorktrees() {
  const ws = currentWorkspacePath();
  const candidates = [...worktreePreview];
  if (!candidates.length) return;
  const confirmed = await showConfirmDialog({
    title: '清理已合并工作树',
    message: `确定清理以下 ${candidates.length} 个已合并工作树吗？`,
    detail: candidates.join('\n'),
    detailMono: true,
    confirmText: '确认清理',
    danger: true
  });
  if (!confirmed) return;
  const res = await postJson('/api/git/worktrees/prune-orphans', { workspacePath: ws, deleteMergedBranches: true, candidates });
  showToast(`已清理 ${res.removedCount} 个工作树。${(res.logs || []).join(" · ")}`);
  if (!$('modalWorktrees').hidden && currentWorkspacePath() === ws) await openWorktreesModal();
}

let searchRequest, searchDelay;
function cancelGlobalSearch() {
  clearTimeout(searchDelay);
  searchRequest?.controller.abort();
  searchRequest = null;
}

function openSearchModal() {
  cancelGlobalSearch();
  const projects = $('searchProject');
  const previous = projects.value;
  projects.replaceChildren(new Option('所有项目', ''), ...getKnownWorkspaces().map(ws => new Option(basename(ws), ws)));
  projects.value = previous;
  if (projects.selectedIndex < 0) projects.selectedIndex = 0;
  syncCustomSelect(projects);
  $('modalSearch').hidden = false;
  $('globalSearchInput').focus();
  $('globalSearchInput').select();
}

async function runGlobalSearch() {
  const q = $('globalSearchInput').value.trim();
  const params = new URLSearchParams({ q, limit: 50, project: $('searchProject').value, role: $('searchRole').value.trim() });
  const url = '/api/search?' + params;
  if (searchRequest?.url === url) return;
  cancelGlobalSearch();
  if (!q) {
    $('globalSearchResults').innerHTML = '<div class="rc-desc">请输入搜索关键词。</div>';
    return;
  }
  const controller = new AbortController();
  searchRequest = { url, controller };
  const results = $('globalSearchResults');
  results.textContent = '正在搜索…';
  let hits;
  try {
    hits = await api(url, { signal: controller.signal, silent: true });
  } catch {
    if (!controller.signal.aborted) results.textContent = '搜索失败，请重试。';
    return;
  } finally {
    if (searchRequest?.controller === controller) searchRequest = null;
  }
  if (controller.signal.aborted || $('modalSearch').hidden) return;
  if (!hits.length) {
    $('globalSearchResults').innerHTML = '<div class="rc-desc">未找到匹配的历史消息。</div>';
    return;
  }
  $('globalSearchResults').innerHTML = hits.map((h) =>
    `<button class="search-hit-item" data-hit-conv="${escapeHtml(h.conversationId)}" data-hit-msg="${h.messageId}" type="button">` +
      `<div class="search-hit-meta">` +
        `<span><strong>${escapeHtml(h.conversationTitle)}</strong> · ${escapeHtml(h.senderName)}</span>` +
        `<span>${escapeHtml((h.createdAt || '').slice(0, 19).replace('T', ' '))}</span>` +
      `</div>` +
      `<div class="search-hit-snippet">${escapeHtml(h.snippet)}</div>` +
    `</button>`
  ).join('');
}

async function jumpToSearchHit(convId, msgId) {
  cancelGlobalSearch();
  $('modalSearch').hidden = true;
  if (state.activeId !== convId && !await selectConversation(convId)) return;
  if (!findMsg(Number(msgId)) && !await loadMessagePage('before', Number(msgId) + 1)) return;
  if (state.activeId === convId) jumpToTimelineMessage(msgId, 'msg-highlight');
}

async function exportActiveConversationMarkdown() {
  if (!state.activeId) {
    showToast('请先打开一个会话再导出 Markdown', 'error');
    return;
  }
  const res = await api(`/api/conversations/${state.activeId}/export/markdown`);
  const safeName = (res.title || 'chorus-chat').replace(/[\\/:*?"<>|]/g, '_');
  const blob = new Blob([res.markdown || ''], { type: 'text/markdown;charset=utf-8' });
  const url = URL.createObjectURL(blob);
  const a = document.createElement('a');
  a.href = url;
  a.download = `${safeName}.md`;
  document.body.appendChild(a);
  a.click();
  a.remove();
  URL.revokeObjectURL(url);
  showToast(`已导出 ${safeName}.md`);
}

async function loadDevPorts() {
  const ports = await api('/api/system/ports');
  const box = $('previewPortChips');
  if (!ports.length) {
    box.innerHTML = '<span class="rc-desc">暂未探测到本机其他监听中的开发端口（如 3000/5173/8080）。</span>';
    return;
  }
  box.innerHTML = ports.map((p) =>
    `<button class="port-chip" data-port-url="${escapeHtml(p.url)}" type="button">:${p.port} · ${escapeHtml(p.processName)}</button>`
  ).join('');
}

const previewState = {
  activeKind: 'none', // 'none' | 'dev' | 'local'
  currentPath: '',
  currentData: null,
  viewMode: 'rendered', // 'rendered' | 'source'
  imageZoom: 'fit',     // 'fit' | '100' | '140'
  dirFilter: '',
  requestSeq: 0,
};

function formatBytesSize(bytes) {
  const n = Number(bytes || 0);
  if (n < 1024) return `${n} B`;
  if (n < 1024 * 1024) return `${(n / 1024).toFixed(1)} KB`;
  if (n < 1024 * 1024 * 1024) return `${(n / (1024 * 1024)).toFixed(2)} MB`;
  return `${(n / (1024 * 1024 * 1024)).toFixed(2)} GB`;
}

function isLocalhostUrl(url) {
  return /^https?:\/\/(localhost|127\.0\.0\.1|\[::1\])(?::\d+|\/|$)/i.test(String(url || '').trim());
}

function markActivePreviewPill(targetPath) {
  const norm = decodeDisplayPath(targetPath || '').toLowerCase();
  const original = extractRefLineRange(getActiveWorkbenchTab()?.rawPath).cleanTarget;
  const alias = decodeDisplayPath(original).toLowerCase();
  document.querySelectorAll('#timeline .ref-pill').forEach((el) => {
    const target = decodeDisplayPath(extractRefLineRange(el.dataset.refTarget).cleanTarget).toLowerCase();
    el.classList.toggle('is-previewing', !!norm && (target === norm || target === alias));
  });
}

function closeFilePreviewMode() {
  previewState.activeKind = 'none';
  previewState.currentData = null;
  previewState.currentPath = '';
  $('tabPreview')?.classList.remove('is-file-preview');
  if ($('previewFileHeader')) $('previewFileHeader').hidden = true;
  if ($('previewFileViewport')) {
    $('previewFileViewport').hidden = true;
    $('previewFileViewport').replaceChildren();
  }
  markActivePreviewPill('');
  const hasDevSrc = !!($('previewFrame')?.getAttribute('src'));
  if ($('previewFrame')) $('previewFrame').hidden = !hasDevSrc;
  if ($('previewEmptyHint')) $('previewEmptyHint').hidden = hasDevSrc;
}

function loadPreviewUrl(raw) {
  let url = (raw || $('previewUrlInput').value || '').trim();
  if (!url) {
    showToast('请输入预览地址或点击上方端口芯片', 'error');
    return;
  }
  if (!/^https?:\/\//i.test(url)) url = `http://${url}`;
  $('previewUrlInput').value = url;
  $('previewFrame').src = url;
  openWorkbenchTool('preview-dev', { allowToggle: false });
  closeFilePreviewMode();
  previewState.activeKind = 'dev';
  $('previewFrame').hidden = false;
  $('previewEmptyHint').hidden = true;
}

function inspectLocalPath(path) {
  const qs = new URLSearchParams({ path });
  const ws = currentWorkspacePath();
  if (ws) qs.set('workspacePath', ws);
  return api('/api/workspace/inspect?' + qs.toString());
}

function addPreviewTab(fields) {
  return addWorkbenchTab({
    kind: 'file', rawPath: '', fullPath: '', inspectData: null,
    viewMode: 'rendered', imageZoom: 'fit', dirFilter: '', ...fields,
  });
}

function ensurePreviewWidth(max, fraction) {
  if (!hasStoredDrawerWidth() && getCurrentDrawerWidth() < 460) {
    applyPaneWidths(undefined, clampDrawerWidth(Math.min(max, Math.round(window.innerWidth * fraction))), { persist: false });
  }
}

async function openPathPreview(rawPath, opts = {}) {
  const cleanRaw = String(rawPath || '').trim();
  if (!cleanRaw) return;

  const { cleanTarget } = extractRefLineRange(cleanRaw);
  let inspectInput = cleanRaw;
  if (opts.startLine && !/#L\d+/i.test(inspectInput) && !/:(\d+)(?:-(\d+))?$/.test(inspectInput)) {
    inspectInput += opts.endLine && opts.endLine !== opts.startLine ? `#L${opts.startLine}-${opts.endLine}` : `#L${opts.startLine}`;
  }

  const decodedKey = decodeDisplayPath(cleanTarget || cleanRaw).toLowerCase();
  const canonicalId = `file:${decodedKey}`;
  const isDirHint = /[\\/]$/.test(cleanTarget || cleanRaw);
  const meta = getRefVisualMeta(cleanTarget || cleanRaw, false, isDirHint);

  let targetTab = null;
  if (opts.inCurrentTab) {
    const cur = getActiveWorkbenchTab();
    if (cur && cur.kind === 'file') {
      targetTab = cur;
      targetTab.id = canonicalId;
      targetTab.rawPath = cleanRaw;
      targetTab.fullPath = '';
      targetTab.title = basename(decodeDisplayPath(cleanTarget || cleanRaw)) || cleanRaw;
      targetTab.badge = meta.badgeText;
      targetTab.badgeCls = meta.badgeClass;
      targetTab.inspectData = null;
    }
  }
  if (!targetTab) {
    targetTab = workbench.tabs.find((t) => t.id === canonicalId);
  }
  if (!targetTab) {
    targetTab = addPreviewTab({
      id: canonicalId,
      title: basename(decodeDisplayPath(cleanTarget || cleanRaw)) || cleanRaw,
      badge: meta.badgeText,
      badgeCls: meta.badgeClass,
      rawPath: cleanRaw,
    });
  }
  ensurePreviewWidth(540, 0.44);
  // Parallel lookups belong to their own tabs. A later navigation only supersedes this tab's request.
  const seq = ++previewState.requestSeq;
  targetTab.requestSeq = seq;
  targetTab.previewError = '';
  activateWorkbenchTab(targetTab.id, { ensureOpen: true });
  let data;
  try {
    data = await inspectLocalPath(inspectInput);
  } catch (error) {
    if (seq === targetTab.requestSeq && !targetTab.inspectData) {
      targetTab.previewError = error.message || '无法读取路径';
      if (getActiveWorkbenchTab() === targetTab) activateWorkbenchTab(targetTab.id, { ensureOpen: false });
    }
    return;
  }
  if (seq !== targetTab.requestSeq || !workbench.tabs.includes(targetTab)) return;

  const active = workbench.activeTabId === targetTab.id;
  const actualMeta = getRefVisualMeta(data.fullPath || cleanRaw, false, data.kind === 'directory');
  const actualCanonicalId = data.fullPath ? `file:${decodeDisplayPath(data.fullPath).toLowerCase()}` : canonicalId;
  // Deduplicate if alias path resolved to an already open file tab
  const duplicateTab = workbench.tabs.find((t) => t !== targetTab && t.id === actualCanonicalId);
  if (duplicateTab) {
    const idx = workbench.tabs.indexOf(targetTab);
    if (idx >= 0) workbench.tabs.splice(idx, 1);
    if (!active) {
      renderWorkbenchTabs();
      return;
    }
    targetTab = duplicateTab;
    targetTab.requestSeq = seq;
  } else {
    targetTab.id = actualCanonicalId;
  }

  targetTab.title = data.name || targetTab.title;
  targetTab.badge = actualMeta.badgeText;
  targetTab.badgeCls = actualMeta.badgeClass;
  targetTab.fullPath = data.fullPath || cleanRaw;
  targetTab.rawPath = cleanRaw;
  targetTab.inspectData = data;
  targetTab.dirFilter = '';
  if (!opts.keepMode) {
    targetTab.viewMode = (data.viewerType === 'html' || data.viewerType === 'markdown' || data.viewerType === 'svg') ? 'rendered' : 'source';
  }
  if (active) activateWorkbenchTab(targetTab.id, { ensureOpen: false });
  else renderWorkbenchTabs();
}

function openInlineSnippetPreview(lang, code) {
  const snippet = String(code || '');
  if (!snippet.trim()) return;
  const isSvg = String(lang || '').toLowerCase() === 'svg' || /^\s*<svg\b/i.test(snippet);

  let targetTab = workbench.tabs.find((t) => t.isInlineSnippet && t.inspectData?.textContent === snippet);
  if (!targetTab) {
    const num = workbench.inlineSeq++;
    const label = isSvg ? `SVG 片段 #${num}` : `HTML 片段 #${num}`;
    const lineCount = snippet.replace(/\r\n/g, '\n').split('\n').length;
    const byteSize = new Blob([snippet]).size;
    const inspectData = {
      exists: true,
      kind: 'file',
      fullPath: '',
      name: label,
      extension: isSvg ? '.svg' : '.html',
      viewerType: 'html',
      mimeType: isSvg ? 'image/svg+xml' : 'text/html; charset=utf-8',
      sizeBytes: byteSize,
      totalLines: lineCount,
      breadcrumbs: [{ label: isSvg ? '对话 SVG 实时预览' : '对话 HTML 实时预览', fullPath: '' }, { label, fullPath: '' }],
      textContent: snippet,
      isInlineSnippet: true,
      inlineLang: isSvg ? 'svg' : 'html',
    };
    targetTab = addPreviewTab({
      id: `inline:${num}`,
      isInlineSnippet: true,
      title: label,
      badge: isSvg ? 'SVG' : '</>',
      badgeCls: isSvg ? 'b-svg' : 'b-html',
      inspectData,
    });
  }
  ensurePreviewWidth(560, 0.46);
  activateWorkbenchTab(targetTab.id);
}

function renderLocalPreviewHeader() {
  const data = previewState.currentData;
  if (!data) return;

  const crumbsEl = $('previewBreadcrumbs');
  const segs = Array.isArray(data.breadcrumbs) ? data.breadcrumbs : [];
  crumbsEl.innerHTML = segs.map((s, idx) => {
    const isLast = idx === segs.length - 1;
    if (!s.fullPath) {
      return (idx > 0 ? '<span class="crumb-sep">/</span>' : '') +
        `<span class="crumb-seg${isLast ? ' current' : ''}">${escapeHtml(s.label)}</span>`;
    }
    return (idx > 0 ? '<span class="crumb-sep">/</span>' : '') +
      `<button type="button" class="crumb-seg${isLast ? ' current' : ''}" data-crumb-path="${escapeHtml(s.fullPath)}" title="${escapeHtml(s.fullPath)}">${escapeHtml(s.label)}</button>`;
  }).join('') || `<span class="crumb-seg current">${escapeHtml(data.fullPath || data.name || '')}</span>`;
  requestAnimationFrame(() => { crumbsEl.scrollLeft = crumbsEl.scrollWidth; });

  if (data.kind === 'directory') {
    $('previewMetaSize').textContent = `${data.totalEntries ?? (data.entries?.length || 0)} 项`;
  } else if (data.exists) {
    const linesStr = data.totalLines > 0 ? ` · ${data.totalLines} 行` : '';
    $('previewMetaSize').textContent = `${formatBytesSize(data.sizeBytes)}${linesStr}`;
  } else {
    $('previewMetaSize').textContent = data.candidatePaths?.length ? '待选择' : '不存在';
  }

  const supportsRendered = data.exists && (data.viewerType === 'html' || data.viewerType === 'markdown' || data.viewerType === 'svg');
  $('previewModePills').hidden = !supportsRendered;
  if (supportsRendered) {
    $('previewModePills').querySelectorAll('[data-preview-mode]').forEach((btn) => {
      btn.classList.toggle('active', btn.dataset.previewMode === previewState.viewMode);
    });
  }

  const supportsZoom = data.exists && (data.viewerType === 'image' || (data.viewerType === 'svg' && previewState.viewMode === 'rendered'));
  $('previewZoomPills').hidden = !supportsZoom;
  if (supportsZoom) {
    $('previewZoomPills').querySelectorAll('[data-preview-zoom]').forEach((btn) => {
      btn.classList.toggle('active', btn.dataset.previewZoom === previewState.imageZoom);
    });
  }

  const hasDiskPath = data.exists && !data.isInlineSnippet && !!data.fullPath;
  $('btnPreviewOpenExternal').disabled = !hasDiskPath;
  $('btnPreviewReveal').disabled = !hasDiskPath;
  $('btnPreviewOpenVscode').disabled = !hasDiskPath;
  $('btnPreviewRefreshFile').disabled = !!data.isInlineSnippet;
}

function buildDirectoryListHtml(data, filterText) {
  const entries = Array.isArray(data.entries) ? data.entries : [];
  const q = (filterText || '').trim().toLowerCase();
  const filtered = q ? entries.filter((e) => e.name.toLowerCase().includes(q)) : entries;

  const listHtml = filtered.map((e) => {
    const meta = getRefVisualMeta(e.fullPath, false, e.isDirectory);
    const sizeText = e.isDirectory ? '文件夹' : formatBytesSize(e.sizeBytes);
    return `<button type="button" class="dir-entry" data-ref-target="${escapeHtml(e.fullPath)}" data-ref-kind="${e.isDirectory ? 'dir' : 'file'}" data-ref-label="${escapeHtml(e.name)}" title="单击预览/进入 · Ctrl+单击默认应用打开 · 右键更多操作">` +
      `<span class="ref-badge ${meta.badgeClass}">${escapeHtml(meta.badgeText)}</span>` +
      `<span class="dir-entry-name">${escapeHtml(e.name)}</span>` +
      `<span class="dir-entry-meta">${escapeHtml(sizeText)}</span>` +
      `</button>`;
  }).join('') || `<div class="preview-status-card">${q ? '没有匹配该筛选条件的文件或文件夹。' : '当前文件夹为空。'}</div>`;

  return { listHtml, countText: `${filtered.length}${data.entriesTruncated ? '+' : ''} 项` };
}

function buildPreviewCandidates(data) {
  const sameName = basename(data.candidatePaths[0]).toLowerCase() === data.name.toLowerCase();
  const title = sameName ? '选择工作区内的同名项' : '原文件未找到，构建后的文件名可能已变化';
  const rows = data.candidatePaths.map(path => {
    const meta = getRefVisualMeta(path, false, false);
    const line = sameName && data.startLine ? ' data-ref-start="' + data.startLine + '" data-ref-end="' + (data.endLine || data.startLine) + '"' : '';
    return '<button type="button" class="dir-entry preview-match" data-ref-target="' + escapeHtml(path) + '"' + line + '>' +
      '<span class="ref-badge ' + meta.badgeClass + '">' + escapeHtml(meta.badgeText) + '</span>' +
      '<span><strong>' + escapeHtml(basename(path)) + '</strong><small>' + escapeHtml(path) + '</small></span></button>';
  }).join('');
  return '<section class="preview-matches"><h3>' + title + '</h3>' +
    '<p>原路径 ' + escapeHtml(data.fullPath) + '</p>' + rows +
    (data.parentPath ? '<button type="button" class="btn btn-secondary btn-xs" data-crumb-path="' + escapeHtml(data.parentPath) + '">打开上级目录</button>' : '') +
    '</section>';
}

function renderLocalPreviewBody() {
  const data = previewState.currentData;
  const vp = $('previewFileViewport');
  if (!data || !vp) return;

  if (!data.exists) {
    if (data.candidatePaths?.length) {
      vp.innerHTML = buildPreviewCandidates(data);
      return;
    }
    vp.innerHTML = `<div class="preview-status-card">` +
      `<div style="font-size:28px;">⚠️</div>` +
      `<div><strong>路径不存在或无法访问</strong></div>` +
      `<div style="word-break:break-all;font-family:var(--font-mono);font-size:11.5px;">${escapeHtml(data.fullPath || previewState.currentPath)}</div>` +
      (data.parentPath ? `<button type="button" class="btn btn-secondary btn-xs" data-crumb-path="${escapeHtml(data.parentPath)}">打开上级目录</button>` : '') +
      `</div>`;
    return;
  }

  if (data.kind === 'directory') {
    const { listHtml, countText } = buildDirectoryListHtml(data, previewState.dirFilter);

    vp.innerHTML = `<div class="dir-browser">` +
      `<div class="dir-toolbar">` +
        (data.parentPath ? `<button type="button" class="btn btn-ghost btn-xs" data-crumb-path="${escapeHtml(data.parentPath)}" title="返回上级目录">↑ 上级</button>` : '') +
        `<input id="previewDirFilterInput" class="dir-filter" type="text" placeholder="筛选当前目录文件名…" value="${escapeHtml(previewState.dirFilter)}" />` +
        `<span class="dir-count">${countText}</span>` +
      `</div>` +
      `<div class="dir-list">${listHtml}</div>` +
      `</div>`;
    return;
  }

  if (data.viewerType === 'html' && previewState.viewMode === 'rendered') {
    const iframe = document.createElement('iframe');
    iframe.className = 'preview-sandbox-frame';
    // Isolated opaque origin: NEVER include allow-same-origin so local HTML cannot access /api/*
    iframe.setAttribute('sandbox', 'allow-scripts allow-forms allow-modals allow-popups');
    if (data.previewUrl) {
      iframe.src = data.previewUrl;
    } else if (data.isInlineSnippet && data.inlineLang === 'svg') {
      iframe.srcdoc = `<!doctype html><html><head><meta charset="utf-8"><style>html,body{margin:0;width:100%;height:100%;background:#0b0e15;display:flex;align-items:center;justify-content:center;overflow:hidden;}svg{max-width:100%;max-height:100%;width:auto;height:auto;display:block;}</style></head><body>${data.textContent || ''}</body></html>`;
    } else {
      iframe.srcdoc = data.textContent || '';
    }
    vp.replaceChildren(iframe);
    return;
  }

  if (data.viewerType === 'markdown' && previewState.viewMode === 'rendered') {
    vp.innerHTML = `<div class="md-scroll msg-body">${renderMarkdown(data.textContent || '')}</div>`;
    return;
  }

  if ((data.viewerType === 'image' || (data.viewerType === 'svg' && previewState.viewMode === 'rendered')) && data.previewUrl) {
    vp.innerHTML = `<div class="img-stage"><img class="zoom-${escapeHtml(previewState.imageZoom)}" src="${escapeHtml(data.previewUrl)}" alt="${escapeHtml(data.name)}" /></div>`;
    return;
  }

  if (data.viewerType === 'video' && data.previewUrl) {
    vp.innerHTML = `<div class="preview-media-stage"><video controls src="${escapeHtml(data.previewUrl)}"></video></div>`;
    return;
  }

  if (data.viewerType === 'audio' && data.previewUrl) {
    vp.innerHTML = `<div class="preview-media-stage"><audio controls src="${escapeHtml(data.previewUrl)}"></audio></div>`;
    return;
  }

  if (data.viewerType === 'pdf' && data.previewUrl) {
    vp.innerHTML = `<iframe class="preview-sandbox-frame" src="${escapeHtml(data.previewUrl)}"></iframe>`;
    return;
  }

  if (data.viewerType === 'code' || (previewState.viewMode === 'source' && data.textContent != null)) {
    const text = data.textContent ?? '';
    const rawLines = text.replace(/\r\n/g, '\n').split('\n');
    const sLine = data.startLine || 0;
    const eLine = data.endLine || sLine;
    const banner = data.truncated
      ? `<div class="code-trunc-banner"><span>文件较大，仅展示前 512 KB 内容</span><button type="button" class="btn btn-secondary btn-xs" data-ctx-external-current="1">用 VS Code / 默认应用查看完整文件</button></div>`
      : '';
    const rowsHtml = rawLines.map((ln, idx) => {
      const num = idx + 1;
      const isHit = sLine > 0 && num >= sLine && num <= eLine;
      return `<div class="code-line${isHit ? ' hit' : ''}" data-code-line="${num}"><span class="code-ln">${num}</span><span class="code-txt">${escapeHtml(ln || ' ')}</span></div>`;
    }).join('');
    vp.innerHTML = `${banner}<div class="code-scroll">${rowsHtml}</div>`;
    if (sLine > 0) {
      requestAnimationFrame(() => {
        const targetRow = vp.querySelector(`[data-code-line="${sLine}"]`);
        if (targetRow) targetRow.scrollIntoView({ block: 'center', behavior: 'smooth' });
      });
    }
    return;
  }

  vp.innerHTML = `<div class="preview-status-card">` +
    `<div style="font-size:28px;">📦</div>` +
    `<div><strong>该文件类型暂不支持内嵌文本预览</strong></div>` +
    `<div>${escapeHtml(data.name)} (${escapeHtml(formatBytesSize(data.sizeBytes))})</div>` +
    `<div style="display:flex;gap:8px;margin-top:4px;">` +
      `<button type="button" class="btn btn-primary btn-xs" data-ctx-external-current="1">↗ 默认应用打开</button>` +
      `<button type="button" class="btn btn-secondary btn-xs" data-ctx-reveal-current="1">📂 资源管理器定位</button>` +
    `</div>` +
    `</div>`;
}

async function openExternalResource(rawPath, mode = 'default', opts = {}) {
  const target = String(rawPath || '').trim();
  if (!target) return;
  try {
    const ws = typeof currentWorkspacePath === 'function' ? currentWorkspacePath() : '';
    const res = await postJson('/api/system/open-external', {
      path: target,
      workspacePath: ws || null,
      mode,
      tool: opts.tool || null,
      line: opts.line || null
    });
    if (res?.downgradedToReveal && res.message) {
      showToast(res.message, 'error');
    } else if (mode === 'reveal') {
      showToast('已在资源管理器中定位');
    } else if (mode === 'ide') {
      showToast(`已在 ${opts.tool === 'cursor' ? 'Cursor' : 'VS Code'} 中打开`);
    } else if (mode === 'url') {
      showToast('已在系统默认浏览器打开');
    } else {
      showToast('已在默认应用中打开');
    }
  } catch {}
}

function closeRefContextMenu() {
  const menu = $('refContextMenu');
  if (!menu) return;
  menu.hidden = true;
  menu.replaceChildren();
}

function showRefContextMenu(e, info) {
  const menu = $('refContextMenu');
  if (!menu || !info?.target) return;
  closeRefContextMenu();

  const isUrl = info.kind === 'url' || /^https?:\/\//i.test(info.target);
  const { cleanTarget, startLine } = extractRefLineRange(info.target);
  const line = info.startLine || startLine || null;
  const decoded = isUrl ? info.target : decodeDisplayPath(cleanTarget);
  const headText = info.label || basename(decoded) || decoded;

  const items = [];
  if (isUrl) {
    items.push({ action: 'url', icon: '🌐', text: '在默认浏览器打开', kbd: 'Ctrl+单击' });
    if (isLocalhostUrl(info.target)) {
      items.push({ action: 'preview-url', icon: '👁️', text: '在右侧面板内嵌预览', kbd: '单击' });
    }
    items.push({ sep: true });
    items.push({ action: 'copy', icon: '📋', text: '复制链接地址', kbd: '' });
  } else {
    items.push({ action: 'preview', icon: '👁️', text: info.kind === 'dir' ? '在右侧面板浏览目录' : '在右侧面板预览', kbd: '单击' });
    items.push({ action: 'external', icon: '🌐', text: '浏览器 / 默认应用打开', kbd: 'Ctrl+单击' });
    items.push({ action: 'reveal', icon: '📂', text: '在资源管理器定位选中', kbd: '' });
    items.push({ action: 'ide', icon: '💻', text: line ? `在 VS Code 打开 (:${line})` : '在 VS Code 打开', kbd: '' });
    items.push({ sep: true });
    items.push({ action: 'copy', icon: '📋', text: '复制完整路径', kbd: '' });
  }

  menu.innerHTML = `<div class="ctx-head" title="${escapeHtml(decoded)}">${escapeHtml(headText)}</div>` +
    items.map((it) => it.sep
      ? '<div class="ctx-sep"></div>'
      : `<button type="button" class="ctx-item" data-ctx-action="${it.action}"><span>${it.icon} ${escapeHtml(it.text)}</span>${it.kbd ? `<span class="ctx-kbd">${escapeHtml(it.kbd)}</span>` : ''}</button>`
    ).join('');

  menu.hidden = false;
  const rect = menu.getBoundingClientRect();
  const x = Math.min(Math.max(8, e.clientX), Math.max(8, window.innerWidth - rect.width - 10));
  const y = Math.min(Math.max(8, e.clientY), Math.max(8, window.innerHeight - rect.height - 10));
  menu.style.left = `${x}px`;
  menu.style.top = `${y}px`;

  menu.onclick = async (ev) => {
    const btn = ev.target.closest('[data-ctx-action]');
    if (!btn) return;
    ev.stopPropagation();
    const action = btn.dataset.ctxAction;
    closeRefContextMenu();
    if (action === 'preview') {
      await openPathPreview(info.target, { startLine: line, endLine: info.endLine });
    } else if (action === 'preview-url') {
      openDrawerTab('preview', false);
      loadPreviewUrl(info.target);
    } else if (action === 'url') {
      await openExternalResource(info.target, 'url');
    } else if (action === 'external') {
      await openExternalResource(cleanTarget, 'default', { line });
    } else if (action === 'reveal') {
      await openExternalResource(cleanTarget, 'reveal');
    } else if (action === 'ide') {
      await openExternalResource(cleanTarget, 'ide', { tool: 'vscode', line });
    } else if (action === 'copy') {
      let value = decoded;
      if (!isUrl && !/^(?:[A-Za-z]:[\\/]|[\\/])/.test(decoded)) {
        const data = await inspectLocalPath(cleanTarget).catch(() => null);
        if (!data) return;
        if (data.candidatePaths?.length) return openPathPreview(info.target);
        value = data.fullPath || decoded;
      }
      if (await copyText(value)) showToast(isUrl ? '已复制链接地址' : '已复制完整路径');
    }
  };
}

function handleRefNodeClick(e, refNode) {
  if (!refNode) return false;
  e.preventDefault();
  e.stopPropagation();
  closeRefContextMenu();

  const target = refNode.dataset.refTarget || '';
  const kind = refNode.dataset.refKind || 'file';
  const startLine = refNode.dataset.refStart ? Number(refNode.dataset.refStart) : null;
  const endLine = refNode.dataset.refEnd ? Number(refNode.dataset.refEnd) : null;
  const isUrl = kind === 'url' || /^https?:\/\//i.test(target);

  if (e.ctrlKey || e.metaKey) {
    openExternalResource(isUrl ? target : target.replace(/#L\d+(?:-L?\d+)?$/i, ''), isUrl ? 'url' : 'default', { line: startLine });
    return true;
  }

  if (isUrl) {
    if (isLocalhostUrl(target)) {
      openDrawerTab('preview', false);
      loadPreviewUrl(target);
    } else {
      openExternalResource(target, 'url');
    }
    return true;
  }

  openPathPreview(target, {
    startLine,
    endLine,
    inCurrentTab: refNode.classList.contains('preview-match') || (refNode.classList.contains('dir-entry') && kind === 'dir'),
  });
  return true;
}

function handleRefNodeContextMenu(e, refNode) {
  if (!refNode) return false;
  e.preventDefault();
  e.stopPropagation();
  const target = refNode.dataset.refTarget || '';
  if (!target) return false;
  showRefContextMenu(e, {
    target,
    kind: refNode.dataset.refKind || 'file',
    label: refNode.dataset.refLabel || '',
    startLine: refNode.dataset.refStart ? Number(refNode.dataset.refStart) : null,
    endLine: refNode.dataset.refEnd ? Number(refNode.dataset.refEnd) : null,
  });
  return true;
}

const LS_SIDEBAR_WIDTH = 'chorus_sidebar_width';
const LS_DRAWER_WIDTH = 'chorus_drawer_width';

function hasStoredDrawerWidth() {
  try { return !!localStorage.getItem(LS_DRAWER_WIDTH); }
  catch { return false; }
}

function getCurrentSidebarWidth() {
  const el = $('sidebar');
  const w = el ? el.getBoundingClientRect().width : 0;
  return w > 0 ? w : 244;
}

function getCurrentDrawerWidth() {
  const el = $('rightDrawer');
  const w = el ? el.getBoundingClientRect().width : 0;
  return w > 0 ? w : 336;
}

function clampSidebarWidth(px) {
  const drawerW = $('appShell')?.classList.contains('drawer-collapsed') ? 0 : getCurrentDrawerWidth();
  const maxLeft = Math.max(200, Math.min(440, window.innerWidth - drawerW - 320));
  return Math.round(Math.max(180, Math.min(maxLeft, Number(px) || 244)));
}

function clampDrawerWidth(px) {
  const sideW = $('appShell')?.classList.contains('sidebar-collapsed') ? 0 : getCurrentSidebarWidth();
  const maxRight = Math.max(280, Math.min(Math.round(window.innerWidth * 0.75), window.innerWidth - sideW - 300));
  return Math.round(Math.max(260, Math.min(maxRight, Number(px) || 336)));
}

function applyPaneWidths(sidebarPx, drawerPx, { persist = false } = {}) {
  const shell = $('appShell');
  if (!shell) return;

  if (sidebarPx !== undefined) {
    if (sidebarPx === null) {
      shell.style.removeProperty('--sidebar-custom-width');
      if (persist) { try { localStorage.removeItem(LS_SIDEBAR_WIDTH); } catch {} }
    } else {
      const clamped = clampSidebarWidth(sidebarPx);
      shell.style.setProperty('--sidebar-custom-width', `${clamped}px`);
      if (persist) { try { localStorage.setItem(LS_SIDEBAR_WIDTH, String(clamped)); } catch {} }
    }
  }

  if (drawerPx !== undefined) {
    if (drawerPx === null) {
      shell.style.removeProperty('--drawer-custom-width');
      if (persist) { try { localStorage.removeItem(LS_DRAWER_WIDTH); } catch {} }
    } else {
      const clamped = clampDrawerWidth(drawerPx);
      shell.style.setProperty('--drawer-custom-width', `${clamped}px`);
      if (persist) { try { localStorage.setItem(LS_DRAWER_WIDTH, String(clamped)); } catch {} }
    }
  }

  const effectiveDrawer = drawerPx === null
    ? 336
    : (drawerPx !== undefined ? clampDrawerWidth(drawerPx) : getCurrentDrawerWidth());
  state.drawerWide = effectiveDrawer >= 520;
  shell.classList.toggle('drawer-wide', state.drawerWide);
  const wideBtn = $('btnToggleWideDrawer');
  if (wideBtn) {
    wideBtn.classList.toggle('active', state.drawerWide);
    wideBtn.title = state.drawerWide ? '还原右侧工作台宽度' : '宽屏展开右侧工作台';
  }
}

function restoreSavedPaneWidths() {
  try {
    const s = Number(localStorage.getItem(LS_SIDEBAR_WIDTH));
    const d = Number(localStorage.getItem(LS_DRAWER_WIDTH));
    applyPaneWidths(
      Number.isFinite(s) && s >= 180 ? s : undefined,
      Number.isFinite(d) && d >= 260 ? d : undefined,
      { persist: false }
    );
  } catch {}
}

function wirePaneResizer(el, side) {
  if (!el) return;
  el.addEventListener('pointerdown', (e) => {
    if (e.button !== 0) return;
    e.preventDefault();
    const shell = $('appShell');
    const hud = $('paneResizeHud');
    const startX = e.clientX;
    const startWidth = side === 'left' ? getCurrentSidebarWidth() : getCurrentDrawerWidth();
    let latestWidth = startWidth;

    el.setPointerCapture(e.pointerId);
    el.classList.add('dragging');
    shell?.classList.add('is-resizing');

    const updateHud = (px, cx, cy) => {
      if (!hud) return;
      hud.hidden = false;
      hud.textContent = `${side === 'left' ? '左侧栏' : '右侧面板'} ${px} px`;
      hud.style.left = `${Math.min(window.innerWidth - 140, Math.max(12, cx + 14))}px`;
      hud.style.top = `${Math.min(window.innerHeight - 40, Math.max(50, cy - 16))}px`;
    };

    const onMove = (ev) => {
      const delta = ev.clientX - startX;
      if (side === 'left') {
        latestWidth = clampSidebarWidth(startWidth + delta);
        applyPaneWidths(latestWidth, undefined, { persist: false });
      } else {
        latestWidth = clampDrawerWidth(startWidth - delta);
        applyPaneWidths(undefined, latestWidth, { persist: false });
      }
      updateHud(latestWidth, ev.clientX, ev.clientY);
    };

    const onEnd = () => {
      el.classList.remove('dragging');
      shell?.classList.remove('is-resizing');
      if (hud) hud.hidden = true;
      if (side === 'left') applyPaneWidths(latestWidth, undefined, { persist: true });
      else applyPaneWidths(undefined, latestWidth, { persist: true });
      el.removeEventListener('pointermove', onMove);
      el.removeEventListener('pointerup', onEnd);
      el.removeEventListener('pointercancel', onEnd);
    };

    el.addEventListener('pointermove', onMove);
    el.addEventListener('pointerup', onEnd);
    el.addEventListener('pointercancel', onEnd);
  });

  el.addEventListener('dblclick', () => {
    if (side === 'left') {
      applyPaneWidths(null, undefined, { persist: true });
      showToast('左侧工作区栏已恢复默认宽度');
    } else {
      const resetPx = previewState.activeKind === 'local' ? clampDrawerWidth(480) : null;
      applyPaneWidths(undefined, resetPx, { persist: true });
      if (resetPx !== null) {
        try { localStorage.removeItem(LS_DRAWER_WIDTH); } catch {}
      }
      showToast('右侧面板已恢复默认宽度');
    }
  });
}

function initPaneResizers() {
  restoreSavedPaneWidths();
  wirePaneResizer($('sidebarResizer'), 'left');
  wirePaneResizer($('drawerResizer'), 'right');
  window.addEventListener('resize', () => {
    const shell = $('appShell');
    if (!shell) return;
    const hasSide = !!shell.style.getPropertyValue('--sidebar-custom-width');
    const hasDraw = !!shell.style.getPropertyValue('--drawer-custom-width');
    if (hasSide || hasDraw) {
      applyPaneWidths(
        hasSide ? getCurrentSidebarWidth() : undefined,
        hasDraw ? getCurrentDrawerWidth() : undefined,
        { persist: false }
      );
    }
  });
}

function toggleWideDrawer() {
  const isCurrentlyWide = getCurrentDrawerWidth() >= 520 || state.drawerWide;
  const targetPx = isCurrentlyWide
    ? clampDrawerWidth(340)
    : clampDrawerWidth(Math.min(720, Math.round(window.innerWidth * 0.48)));
  applyPaneWidths(undefined, targetPx, { persist: true });
}

// ---- Sending Messages ----

async function sendFromComposer(textarea, sendMode = 'auto') {
  const origin = composerDraft();
  if (origin.sending || loadingConversation) return;
  if (origin.uploads) {
    showToast('附件上传中，请在上传完成后发送');
    return;
  }
  const raw = textarea.value;
  const text = raw.trim();
  const hasAtts = state.pendingFiles.length > 0 || state.pendingAttachments.length > 0;
  if (!text && !hasAtts) return;

  const shortcut = shortcutCommand(textarea);
  const commandText = shortcut ? shortcut.command.trim() : text;
  if (!commandText.includes('\n') && SLASH_COMMANDS.some(c => c.cmd.trim().split(' ')[0] === commandText.split(/\s/)[0])) {
    let ok;
    try { ok = await handleSlashUiOrServer(commandText); }
    catch { return; }
    if (ok !== false && origin === composerDraft() && textarea.value === raw) {
      if (shortcut) textarea.setRangeText('', shortcut.start, shortcut.end, 'end');
      else textarea.value = '';
      shortcutRanges.delete(origin);
      saveEditedComposer(textarea);
    }
    return;
  }

  const effectiveText = text || (state.pendingAttachments.some((a) => a.kind === 'image') ? '请查看附带的图片。' : '请查看附带的文件。');
  const filePaths = [...state.pendingFiles];
  const attachments = [...state.pendingAttachments];

  const sourceKey = composerKey;
  const sourceProject = workspace.path();
  const sourceRoom = workspace.draftRoomKey();
  const recipientMemberId = review.recipientFor(effectiveText);
  const version = selectionVersion;
  let recipient = state.activeId;
  origin.sending = true;
  textarea.value = '';
  origin.text = '';
  origin.files.splice(0, filePaths.length);
  origin.attachments.splice(0, attachments.length);
  renderAttachmentStrips();

  async function attachCreated(detail) {
    recipient = detail.conversation.id;
    drafts.set(recipient, origin);
    if (!state.conversations.some(item => item.conversation.id === recipient)) {
      conversationListVersion++;
      state.conversations.unshift({ conversation: detail.conversation, members: detail.members || [] });
      renderConversationLists();
    }
    if (!loadingConversation && selectionVersion === version && composerDraft() === origin)
      await selectConversation(recipient, true, detail);
    if (composerKey !== sourceKey && drafts.get(sourceKey) === origin) forgetDraft(sourceKey);
  }

  try {
    if (!state.activeId && state.draftRoom) {
      const draft = state.draftRoom;
      const snippet = effectiveText.replace(/@[a-zA-Z0-9_\-\u4e00-\u9fa5:/\\.]+/g, '').trim().slice(0, 18);
      const cleanTitle = draft.titleCustomized && draft.title
        ? draft.title
        : (draft.kind === 'group'
          ? (draft.teamName && snippet ? `${draft.teamName} · ${snippet}` : (draft.title || snippet || '多智能体协同群聊'))
          : (snippet || draft.title || '单聊会话'));

      let dto;
      if (draft.kind === 'group' && draft.teamId && !draft.customized) {
        dto = await postJson(`/api/teams/${encodeURIComponent(draft.teamId)}/launch`, {
          workspacePath: draft.workspacePath || state.heroWorkspace || state.settings.defaultWorkspace,
          title: cleanTitle,
          useWorktree: draft.useWorktree
        });
      } else {
        dto = await postJson('/api/conversations', {
          title: cleanTitle,
          kind: draft.kind,
          teamId: draft.teamId,
          groupMode: draft.groupMode || 'mention',
          maxAutoHops: draft.maxAutoHops ?? 3,
          requireStageApproval: !!draft.requireStageApproval,
          workspacePath: draft.workspacePath || state.heroWorkspace || state.settings.defaultWorkspace,
          useWorktree: !!draft.useWorktree,
          members: draft.members.map((m) => ({
            agentId: m.agentId,
            roleKey: m.roleKey || '',
            displayName: m.displayName || '',
            memberHandle: m.memberHandle || '',
            rolePrompt: m.rolePrompt || '',
            isModerator: !!m.isModerator,
            modelOverride: m.modelOverride || '',
            reasoningEffortOverride: m.reasoningEffortOverride || ''
          }))
        });
      }
      await attachCreated(dto);
    } else if (!recipient) {
      const usable = getExecutableAgents();
      if (usable.length === 0) {
        openSettingsModal('agents');
        throw new Error('未检测到可用的本地智能体，请先在设置中探测 CLI');
      }
      const pickedId = $('heroDirectAgent')?.value || usable[0].id;
      const pickedAgent = usable.find((a) => a.id === pickedId) || usable[0];
      const modelOverride = $('heroDirectModel')?.value || '';
      const effortOverride = state.heroDirectEffort || '';
      const cleanTitle = effectiveText.replace(/@[a-zA-Z0-9_\-\u4e00-\u9fa5:/\\.]+/g, '').trim().slice(0, 22) || `${pickedAgent.name} 单聊`;

      const dto = await postJson('/api/conversations', {
        title: cleanTitle,
        kind: 'direct',
        groupMode: 'mention',
        maxAutoHops: 1,
        workspacePath: state.heroWorkspace || state.settings.defaultWorkspace,
        useWorktree: !!state.heroUseWorktree,
        members: [{ agentId: pickedAgent.id, rolePrompt: '', isModerator: false, modelOverride, reasoningEffortOverride: effortOverride }]
      });
      await attachCreated(dto);
    }

    const res = await postJson(`/api/conversations/${recipient}/messages`,
      { content: effectiveText, filePaths, attachments, mode: sendMode, recipientMemberId });
    if (sourceRoom !== recipient) await workspace.saveDraft(sourceProject, sourceRoom, null, true);
    if (res?.queued) {
      if (state.detail && state.activeId === recipient && Array.isArray(res.queue)) {
        state.detail.queuedMessages = res.queue;
        renderQueuedMessages();
      }
      showToast('已加入待发队列（本步完成后自动插话，或点 ⚡ 立即插话）');
    } else if (sendMode === 'interject') {
      showToast('已中止当前回复并立即插话');
    }
  } catch (error) {
    const visible = composerDraft() === origin;
    const next = visible ? composerInput().value : origin.text;
    origin.text = next ? raw + '\n' + next : raw;
    origin.files.unshift(...filePaths.filter(f => !origin.files.includes(f)));
    origin.attachments.unshift(...attachments.filter(a => !origin.attachments.some(b => b.id === a.id)));
    if (visible) { composerInput().value = origin.text; renderAttachmentStrips(); }
    if (!error.reported) showToast(error.message, 'error');
  } finally {
    origin.sending = false;
    if (composerDraft() === origin) origin.text = composerInput().value;
    else saveInactiveDraft(recipient || sourceKey, origin);
    await workspace.saveDraft(sourceProject, recipient || sourceRoom, origin, true);
  }
}

function initTooltips() {
  const tipEl = $('uiTooltip');
  if (!tipEl) return;
  let timer = null;
  let activeTarget = null;

  const hideTip = () => {
    clearTimeout(timer);
    timer = null;
    activeTarget = null;
    tipEl.hidden = true;
  };

  document.addEventListener('mouseover', (e) => {
    const el = e.target.closest('[title], [data-tip]');
    if (!el) return;
    if (el.hasAttribute('title')) {
      const txt = el.getAttribute('title');
      if (txt?.trim()) {
        const previousTip = el.getAttribute('data-tip');
        const label = el.getAttribute('aria-label');
        if (el.matches('button, [role="button"], a[href]') && !el.hasAttribute('aria-labelledby')
            && (!label || label === previousTip) && !/[\p{L}\p{N}]/u.test(el.textContent)) {
          el.setAttribute('aria-label', txt);
        }
        el.setAttribute('data-tip', txt);
      }
      el.removeAttribute('title');
    }
    const text = el.getAttribute('data-tip');
    if (!text) return;
    if (activeTarget === el && !tipEl.hidden) return;
    activeTarget = el;
    clearTimeout(timer);
    timer = setTimeout(() => {
      if (activeTarget !== el || !document.body.contains(el)) return;
      tipEl.textContent = text;
      tipEl.hidden = false;
      const rect = el.getBoundingClientRect();
      const tipRect = tipEl.getBoundingClientRect();
      let top = rect.top - tipRect.height - 6;
      if (top < 6) top = rect.bottom + 6;
      let left = rect.left + (rect.width - tipRect.width) / 2;
      left = Math.max(8, Math.min(left, window.innerWidth - tipRect.width - 8));
      tipEl.style.top = `${Math.round(top)}px`;
      tipEl.style.left = `${Math.round(left)}px`;
    }, 110);
  });

  document.addEventListener('mouseout', (e) => {
    if (!activeTarget) return;
    const to = e.relatedTarget;
    if (to && activeTarget.contains(to)) return;
    hideTip();
  });

  document.addEventListener('mousedown', hideTip);
  document.addEventListener('keydown', hideTip);
  document.addEventListener('scroll', hideTip, true);
}

// ---- Event Bindings ----

function bindModalFocus() {
  if (modalFocusBound) return;
  modalFocusBound = true;
  const dialogs = [...document.querySelectorAll('.modal-backdrop, #imageLightbox')];
  const stack = [];
  let previousFocus = document.activeElement;
  const returnTo = new WeakMap();
  const isolated = new Map();
  const focusable = modal => [...modal.querySelectorAll('button, input, select, textarea, a[href], [tabindex]')]
    .filter(el => !el.disabled && el.tabIndex >= 0 && el.getClientRects().length);
  const focusFirst = modal => (focusable(modal)[0] || modal).focus({ preventScroll: true });
  const syncIsolation = () => {
    const top = stack.at(-1);
    for (const el of document.body.children) {
      const isTopMenu = activeCselectPortal?.menu === el && top?.contains(activeCselectPortal.trigger);
      const shouldIsolate = top && el !== top && !isTopMenu;
      if (shouldIsolate && !isolated.has(el)) {
        isolated.set(el, { inert: el.inert, ariaHidden: el.getAttribute('aria-hidden') });
        el.inert = true;
        el.setAttribute('aria-hidden', 'true');
      } else if (!shouldIsolate && isolated.has(el)) {
        const old = isolated.get(el);
        el.inert = old.inert;
        if (old.ariaHidden === null) el.removeAttribute('aria-hidden');
        else el.setAttribute('aria-hidden', old.ariaHidden);
        isolated.delete(el);
      }
    }
  };
  const removeFromStack = modal => {
    const index = stack.indexOf(modal);
    if (index >= 0) stack.splice(index, 1);
  };
  modalLayerManager = {
    tryCloseTop: (close) => {
      const top = stack.at(-1);
      return top ? close(top) : false;
    },
    sync: syncIsolation
  };
  document.addEventListener('focusin', e => {
    const top = stack.at(-1);
    if (top && !top.hidden && !top.contains(e.target) && e.target !== activeCselectPortal?.menu && !activeCselectPortal?.menu?.contains(e.target)) {
      focusFirst(top);
      return;
    }
    if (!dialogs.some(d => !d.hidden && d.contains(e.target))) previousFocus = e.target;
  });
  for (const modal of dialogs) {
    modal.tabIndex = -1;
    modal.setAttribute('role', 'dialog');
    modal.setAttribute('aria-modal', 'true');
    const title = modal.querySelector('h2, h3');
    if (title) { title.id ||= modal.id + 'Title'; modal.setAttribute('aria-labelledby', title.id); }
    new MutationObserver(() => {
      const index = stack.indexOf(modal);
      if (!modal.hidden) {
        removeFromStack(modal);
        const current = document.activeElement;
        if (index < 0) returnTo.set(modal, modal.contains(current) ? previousFocus : current);
        stack.push(modal);
        syncIsolation();
        const focus = modal.contains(current) && !current.inert && !current.closest('[inert]')
          ? current
          : (focusable(modal)[0] || modal);
        focus.focus({ preventScroll: true });
      } else if (modal.hidden && index >= 0) {
        stack.splice(index, 1);
        syncIsolation();
        const top = stack.at(-1);
        const old = returnTo.get(modal);
        if (old?.isConnected && old.getClientRects().length && (!top || top.contains(old)) && !old.closest('[inert]'))
          old.focus({ preventScroll: true });
        else if (top) focusFirst(top);
      }
    }).observe(modal, { attributes: true, attributeFilter: ['hidden'] });
  }
  document.addEventListener('keydown', e => {
    if (isImeKey(e)) return;
    const modal = stack.at(-1);
    if (modal && e.key === 'Tab') {
      const items = focusable(modal);
      if (!items.length) { e.preventDefault(); return; }
      const index = items.indexOf(document.activeElement);
      const outside = index < 0;
      if (outside || e.shiftKey && index === 0 || !e.shiftKey && index === items.length - 1) {
        e.preventDefault();
        (e.shiftKey && !outside ? items.at(-1) : items[0]).focus();
      }
    }
    if (e.repeat) return;
    const nav = e.target.closest('.conv-item-main');
    if (nav && (e.key === 'Enter' || e.key === ' ') &&
        !(e.target !== nav && e.target.closest('button, a[href], input, select, textarea'))) {
      e.preventDefault();
      nav.click();
    }
  });
}

function bindEvents() {
  agentSwitch.bind();
  $('timeline').addEventListener('click', event => {
    const header = event.target.closest('.thinking-box-toggle');
    if (header) showReply(header.closest('[data-msg-id]'));
  }, true);
  thinkingTrace.bind($('timeline'));
  initCustomSelects();
  initTooltips();
  bindWindowControls();
  bindWorkspaceControls();
  bindLaunchers();
  bindAttachments();
  bindWorkbenchControls();
  bindModalActions();
  bindConversationTree();
  bindRoomCreation();
  bindRunControls();
  bindComposers();
  bindTimelineActions();
  bindRoomTools();
  bindTerminalControls();
  bindArenaControls();
  bindSummaryControls();
  bindAgentManager();
  bindRelayForm();
  bindProjectTools();
  bindFilePreviewControls();
}

function autoGrow(textarea) {
  textarea.style.height = 'auto';
  textarea.style.height = `${Math.min(200, Math.max(44, textarea.scrollHeight))}px`;
}

function saveEditedComposer(textarea) {
  autoGrow(textarea);
  persistComposerSession();
  workspace.persist();
}

function closeLightbox() {
  if (!$('imageLightbox')) return;
  $('imageLightbox').hidden = true;
  $('imageLightboxImg').removeAttribute('src');
}

async function pickFile(onPicked) {
  const res = await postJson('/api/system/pick-file');
  if (res?.path) await onPicked(res.path);
  else if (res?.supported === false) showToast('当前为浏览器模式，请手动输入可执行文件路径', 'error');
}

async function handleCodeAction(button) {
  if (button.hasAttribute('data-code-toggle')) return handleCodeBlockToggle(button);
  const code = button.closest('.code-block-wrap')?.querySelector('pre code')?.textContent;
  if (code === undefined) return;
  if (button.classList.contains('btn-preview-code')) {
    openInlineSnippetPreview(button.dataset.previewLang || 'html', code);
  } else if (await copyText(code)) {
    button.textContent = '已复制';
    setTimeout(() => { button.textContent = '复制'; }, 1200);
  }
}

function startInlineRename(convId, currentTitle, targetEl, isDraftTitle = false) {
  if ((!convId && !isDraftTitle) || targetEl.querySelector('.rename-inline-input')) return;
  const inp = document.createElement('input');
  inp.type = 'text';
  inp.className = 'rename-inline-input';
  inp.value = currentTitle;
  targetEl.textContent = '';
  targetEl.appendChild(inp);
  inp.focus();
  inp.select();

  let finished = false;
  const commit = async (save) => {
    if (finished) return;
    finished = true;
    const next = inp.value.trim();
    if (save && next && next !== currentTitle) {
      if (isDraftTitle && state.draftRoom) {
        state.draftRoom.title = next;
        state.draftRoom.titleCustomized = true;
        targetEl.textContent = next;
        showToast('草稿标题已更新');
        return;
      }
      await api(`/api/conversations/${convId}`, { method: 'PATCH', body: JSON.stringify({ title: next }) });
      await loadConversations();
      if (state.detail?.conversation?.id === convId) {
        state.detail.conversation.title = next;
        $('convTitle').textContent = next;
        if (!$('heroView').hidden) $('heroTitle').textContent = next;
      }
      showToast('会话名称已更新');
    } else {
      targetEl.textContent = currentTitle;
    }
  };
  inp.addEventListener('keydown', (e) => {
    if (isImeKey(e)) return;
    if (e.key === 'Enter') { e.preventDefault(); commit(true); }
    else if (e.key === 'Escape') { e.preventDefault(); commit(false); }
  });
  inp.addEventListener('blur', () => commit(true));
}

function bindWindowControls() {
  document.querySelectorAll('.drag-region').forEach((el) => {
    const interactiveSelector = 'button, input, select, textarea, a, [role="button"], [contenteditable]:not([contenteditable="false"]), .window-controls, .panel-toggles, .ide-dropdown-wrap, .brand-identity';
    el.addEventListener('mousedown', (e) => {
      if (e.button !== 0 || e.target.closest(interactiveSelector)) return;
      postDesktopMessage({ type: 'window-drag' });
    });
    el.addEventListener('dblclick', (e) => {
      if (e.target.closest(interactiveSelector)) return;
      postDesktopMessage({ type: 'window-toggle-max' });
    });
  });

  $('btnWinMin').onclick = () => postJson('/api/system/window/minimize');
  $('btnWinMax').onclick = async () => {
    const res = await postJson('/api/system/window/toggle-maximize');
    if (res?.supported) window.__chorusWindowState?.(!!res.maximized);
  };
  $('btnWinClose').onclick = () => postJson('/api/system/window/close');

  function setSidebar(collapsed) {
    $('appShell').classList.toggle('sidebar-collapsed', collapsed);
    $('btnExpandSidebar').hidden = !collapsed;
    $(collapsed ? 'btnExpandSidebar' : 'btnToggleSidebar').focus();
  }
  $('btnToggleSidebar').onclick = () => setSidebar(true);
  $('btnExpandSidebar').onclick = () => setSidebar(false);

  async function navigate(delta) {
    const next = state.historyIdx + delta;
    if (next < 0 || next >= state.history.length) return;
    if (!await selectConversation(state.history[next], false)) return;
    state.historyIdx = next;
    updateHistoryButtons();
  }
  $('btnNavBack').onclick = () => navigate(-1);
  $('btnNavForward').onclick = () => navigate(1);

  $('convSearchInput').addEventListener('input', (e) => {
    state.searchQuery = e.target.value;
    renderConversationLists();
  });

  for (const [selector, key, open] of [
    ['[data-open-effort]', 'effort', openEffortPopover],
    ['[data-toggle-perm]', 'perm', openPermPopover]
  ]) {
    document.querySelectorAll(selector).forEach((btn, idx) => {
      btn.dataset.anchorKey = `${key}_${idx}`;
      btn.onclick = e => {
        e.stopPropagation();
        open(btn);
      };
    });
  }
}

function bindWorkspaceControls() {
  // Folder pickers
  const pickFolder = async (onPicked) => {
    const res = await postJson('/api/system/pick-folder');
    if (res?.path) await onPicked(res.path);
    else if (res && res.supported === false) showToast('当前为浏览器模式，请在设置中手动输入目录路径', 'error');
  };

  $('btnPickDefaultWs').onclick = () => pickFolder(path => applyWorkspaceSelection(path, 'default'));
  for (const id of ['btnWorkspaceBreadcrumb', 'btnHeroWs', 'groupBannerWsBtn']) {
    const button = $(id);
    if (!button) continue;
    button.onclick = e => {
      e.stopPropagation();
      const scope = state.draftRoom ? 'draft' : state.activeId ? 'active' : 'hero';
      openWorkspacePopover(button, id === 'btnHeroWs' ? 'hero' : scope);
    };
  }
  if ($('btnHeroWtToggle')) {
    $('btnHeroWtToggle').onclick = () => {
      state.heroUseWorktree = !state.heroUseWorktree;
      renderHeroState();
    };
  }
  if ($('groupBannerWtBtn')) {
    $('groupBannerWtBtn').onclick = () => {
      if (!state.draftRoom) return;
      state.draftRoom.useWorktree = !state.draftRoom.useWorktree;
      renderDraftRoom();
    };
  }
  if ($('groupBannerStageGateBtn')) {
    $('groupBannerStageGateBtn').onclick = async () => {
      if (state.draftRoom) {
        state.draftRoom.requireStageApproval = !state.draftRoom.requireStageApproval;
        state.draftRoom.customized = true;
        renderDraftRoom();
        return;
      }
      if (!state.activeId || !state.detail?.conversation) return;
      const next = !state.detail.conversation.requireStageApproval;
      if (!await writeRoomPart('conversation', '', { requireStageApproval: next })) return;
      renderActiveConversation();
    };
  }
  if ($('workspacePopover')) {
    $('workspacePopover').onclick = async (e) => {
      e.stopPropagation();
      const scope = wsPopoverScope || 'hero';
      const browseBtn = e.target.closest('[data-pick-ws-browse]');
      if (browseBtn) {
        closeWorkspacePopover();
        await pickFolder((p) => applyWorkspaceSelection(p, scope));
        return;
      }
      const item = e.target.closest('[data-pick-ws-path]');
      if (item) {
        const path = item.dataset.pickWsPath;
        closeWorkspacePopover();
        await applyWorkspaceSelection(path, scope);
      }
    };
  }
  if ($('btnSidebarAddWorkspace')) {
    $('btnSidebarAddWorkspace').onclick = () => pickFolder(addWorkspaceToSidebar);
  }
  if ($('btnToggleTeamsSection')) {
    $('btnToggleTeamsSection').onclick = () => {
      teamsCollapsed = !teamsCollapsed;
      try { localStorage.setItem(TEAMS_COLLAPSED_KEY, teamsCollapsed ? '1' : '0'); } catch {}
      renderConversationLists();
    };
  }
  if ($('btnAddWsCategory')) {
    $('btnAddWsCategory').onclick = () => {
      creatingWsCategory = !creatingWsCategory;
      renderConversationLists();
    };
  }
  if ($('btnToggleAllWorkspaces')) {
    $('btnToggleAllWorkspaces').onclick = async () => {
      const cats = getNormalizedWorkspaceCategories();
      const known = getKnownWorkspaces(cats);
      const allCol = cats.every((c) => !!c.collapsed) &&
        known.every((w) => collapsedWorkspaces.has(w.toLowerCase()));
      cats.forEach(c => { c.collapsed = !allCol; });
      if (!await persistWorkspaceCategories(cats)) return;
      if (allCol) collapsedWorkspaces.clear();
      else known.forEach(w => collapsedWorkspaces.add(w.toLowerCase()));
      saveCollapsedWorkspaces();
      renderConversationLists();
    };
  }
  if ($('btnSidebarNewDirect')) {
    $('btnSidebarNewDirect').onclick = () => openDirectDraftRoom();
  }
  $('btnPickCreateWs').onclick = () => pickFolder((p) => { $('createWorkspace').value = p; });
  $('btnPickSettingsWs').onclick = () => pickFolder((p) => { $('settingDefaultWorkspace').value = p; });

  if ($('btnPickCustomCmd')) {
    $('btnPickCustomCmd').onclick = () => pickFile((p) => { $('customCmd').value = p; });
  }
}

function bindLaunchers() {
  // IDE dropdown menu
  $('btnOpenIdeMenu').onclick = (e) => {
    e.stopPropagation();
    $('ideMenu').hidden = !$('ideMenu').hidden;
  };
  window.addEventListener('resize', () => {
    closeWorkspacePopover();
    closeRosterModelPopover();
  });
  document.addEventListener('click', (e) => {
    $('ideMenu').hidden = true;
    const pop = $('workspacePopover');
    if (pop && !pop.hidden && !pop.contains(e.target)) {
      closeWorkspacePopover();
    }
    const modelPop = $('rosterModelPopover');
    if (modelPop && !modelPop.hidden && !modelPop.contains(e.target) && !e.target.closest('#groupBannerRoster [data-roster-idx], .cselect-trigger')) {
      closeRosterModelPopover();
    }
  });
  $('ideMenu').onclick = async (e) => {
    const item = e.target.closest('[data-ide-tool]');
    if (!item) return;
    $('ideMenu').hidden = true;
    const res = await postJson('/api/system/open-in-ide', { path: currentWorkspacePath(), tool: item.dataset.ideTool });
    if (!res.opened) showToast('无法打开对应工具，请确认工作目录及 CLI 已安装', 'error');
  };

  // Create, Arena, Summary, Stats, Settings triggers
  $('btnNewGroup').onclick = () => openCreateModal('group');
  if ($('btnNewDirect')) $('btnNewDirect').onclick = () => openDirectDraftRoom();
  $('btnHeroNewGroup').onclick = () => openCreateModal('group');
  $('btnOpenArena').onclick = openArenaModal;
  $('btnHeroArena').onclick = openArenaModal;
  $('btnSummaryModal').onclick = () => openSummaryModal('summary');
  $('btnOpenSummaryFromGit').onclick = () => openSummaryModal('pr');
  $('btnOpenStats').onclick = openStatsModal;
  $('btnOpenSettings').onclick = () => openSettingsModal('general');
  $('btnManageAgents').onclick = () => openSettingsModal('agents');
  $('btnComposerAgents').onclick = () => openDrawerTab('members');
  $('btnGlobalSearch').onclick = openSearchModal;
  $('btnOpenRules').onclick = openRulesModal;
  $('btnOpenWorktrees').onclick = openWorktreesModal;
  $('btnOpenWorktreesFromGit').onclick = openWorktreesModal;
  $('btnExportMd').onclick = exportActiveConversationMarkdown;
  $('btnHeroPrompts').onclick = openPromptsModal;
  $('btnDockPrompts').onclick = openPromptsModal;
  $('btnSaveAsPreset').onclick = savePresetFromCreateModal;
  if ($('heroDirectAgent')) {
    $('heroDirectAgent').onchange = syncHeroDirectModelSelect;
  }
  if ($('directChatAgentSelect')) {
    $('directChatAgentSelect').onchange = async () => {
      const nextAgentId = $('directChatAgentSelect').value;
      const newAg = state.agents.find((a) => a.id === nextAgentId);
      if (!newAg) return;
      if (state.draftRoom && state.draftRoom.members[0]) {
        state.draftRoom.members[0] = {
          ...state.draftRoom.members[0],
          ...draftAgentFields(newAg),
          displayName: '',
          memberHandle: newAg.handle,
          effectiveName: newAg.name,
          effectiveHandle: newAg.handle,
          modelOverride: newAg.defaultModel || ''
        };
        if (!state.draftRoom.titleCustomized) {
          state.draftRoom.title = `${newAg.name} 单聊`;
        }
        renderDraftRoom();
        showToast(`已切换智能体为 ${newAg.name}`);
        return;
      }
      const m = state.detail?.members?.[0];
      if (!m || !state.activeId || m.agentId === nextAgentId) return;
      syncDirectChatSelectors(m);
      agentSwitch.open(m.id, { agentId: nextAgentId });
    };
  }
  if ($('directChatModelSelect')) {
    $('directChatModelSelect').onchange = async () => {
      const nextModel = $('directChatModelSelect').value || '';
      if (state.draftRoom && state.draftRoom.members[0]) {
        state.draftRoom.members[0].modelOverride = nextModel;
        state.draftRoom.customized = true;
        showToast(`单聊模型已设为 ${nextModel || '默认模型'}`);
        return;
      }
      const m = state.detail?.members?.[0];
      if (!m || !state.activeId) return;
      if (!await writeRoomPart('members', `/members/${m.id}`, { modelOverride: nextModel })) return;
      showToast(`${m.agentName} 模型已切换为 ${nextModel || '默认模型'}`);
    };
  }
  const bindAuthStripClicks = (stripEl) => {
    if (!stripEl) return;
    stripEl.onclick = async (e) => {
      const loginBtn = e.target.closest('[data-quick-login]');
      if (loginBtn) {
        const res = await postJson(`/api/agents/${encodeURIComponent(loginBtn.dataset.quickLogin)}/login`);
        showToast(res.message || '已打开原生 CLI 登录终端，完成后可在设置中刷新状态');
        return;
      }
      const cfgBtn = e.target.closest('[data-quick-config-agent]');
      if (cfgBtn) {
        openSettingsModal('agents', cfgBtn.dataset.quickConfigAgent);
      }
    };
  };
  bindAuthStripClicks($('heroAuthWarn'));
  bindAuthStripClicks($('directAuthWarn'));

  if ($('btnOpenTeamsModal')) $('btnOpenTeamsModal').onclick = () => openTeamsModal();
  if ($('teamQuickList')) {
    $('teamQuickList').onclick = (e) => {
      const item = e.target.closest('[data-launch-team]');
      if (item) openTeamDraftRoom(item.dataset.launchTeam);
    };
    $('teamQuickList').onkeydown = (e) => {
      if (isImeKey(e) || e.repeat || e.target.closest('button, a[href], input, select, textarea')) return;
      if (e.key !== 'Enter' && e.key !== ' ') return;
      const item = e.target.closest('.team-quick-item');
      if (item) { e.preventDefault(); openTeamDraftRoom(item.dataset.launchTeam); }
    };
  }
  if ($('heroTeamsBar')) {
    $('heroTeamsBar').onclick = (e) => {
      const manageBtn = e.target.closest('[data-open-teams-from-hero]');
      if (manageBtn) { openTeamsModal(); return; }
      const pill = e.target.closest('[data-hero-team]');
      if (pill) openTeamDraftRoom(pill.dataset.heroTeam, { fromHero: true });
    };
  }
  const editorPane = document.querySelector('#modalTeams .teams-editor-pane');
  if (editorPane) {
    const onTeamFieldDirty = (e) => {
      if (e.target.closest('#teamMembersEditor')) return;
      setTeamEditorDirty(true);
    };
    editorPane.oninput = onTeamFieldDirty;
    editorPane.onchange = onTeamFieldDirty;
  }
  if ($('btnNewTeamForm')) {
    $('btnNewTeamForm').onclick = async () => {
      if (!(await confirmDiscardTeamEdits())) return;
      resetTeamEditor();
      $('teamEditName')?.focus();
    };
  }
  if ($('btnResetTeamForm')) {
    $('btnResetTeamForm').onclick = () => {
      if (state.editingTeamId) {
        const saved = state.presets.find((t) => t.id === state.editingTeamId);
        if (saved) {
          loadTeamIntoEditor(saved, false);
          showToast('已放弃未保存的修改');
          return;
        }
      }
      resetTeamEditor();
    };
  }
  if ($('btnSaveTeam')) $('btnSaveTeam').onclick = saveTeamFromEditor;
  if ($('btnAddTeamRoleSlot')) {
    $('btnAddTeamRoleSlot').onclick = () => {
      setTeamEditorDirty(true);
      appendRoleSlotTo($('teamMembersEditor'), 'team', { allowAutoAgent: true });
    };
  }
  if ($('btnAddCreateRoleSlot')) {
    $('btnAddCreateRoleSlot').onclick = () => appendRoleSlotTo($('createMembersPicker'), 'create', { allowAutoAgent: false });
  }
  bindRoleSlotContainer($('teamMembersEditor'), 'team', { allowAutoAgent: true });
  bindRoleSlotContainer($('createMembersPicker'), 'create', { allowAutoAgent: false });
  if ($('teamsManagerList')) {
    $('teamsManagerList').onclick = async (e) => {
      const launchBtn = e.target.closest('[data-team-launch]');
      if (launchBtn) {
        e.stopPropagation();
        openTeamDraftRoom(launchBtn.dataset.teamLaunch);
        return;
      }
      const cloneBtn = e.target.closest('[data-team-clone]');
      if (cloneBtn) {
        e.stopPropagation();
        await duplicateTeamPreset(cloneBtn.dataset.teamClone, cloneBtn);
        return;
      }
      const resetBtn = e.target.closest('[data-team-reset]');
      if (resetBtn) {
        e.stopPropagation();
        const id = resetBtn.dataset.teamReset;
        if (resetBtn.disabled) return;
        if (state.editingTeamId === id && !(await confirmDiscardTeamEdits())) return;
        resetBtn.disabled = true;
        try {
          const restored = await postJson(`/api/presets/${encodeURIComponent(id)}/reset`);
          await loadPresets();
          if (state.editingTeamId === id) {
            const current = state.presets.find((t) => t.id === id) || restored;
            if (current) loadTeamIntoEditor(current, false);
            else renderTeamsManagerList();
          } else {
            renderTeamsManagerList();
          }
          showToast('已恢复该内置团队的默认配置');
        } catch (error) {
          if (!error?.reported) showToast(`恢复默认失败：${error?.message || error}`, 'error');
        } finally {
          if (resetBtn.isConnected) resetBtn.disabled = false;
        }
        return;
      }
      const delBtn = e.target.closest('[data-team-del]');
      if (delBtn) {
        e.stopPropagation();
        if (delBtn.disabled) return;
        const id = delBtn.dataset.teamDel;
        delBtn.disabled = true;
        try {
          await api(`/api/presets/${encodeURIComponent(id)}`, { method: 'DELETE' });
          await loadPresets();
          if (state.editingTeamId === id) {
            if (state.presets.length > 0) loadTeamIntoEditor(state.presets[0], false);
            else resetTeamEditor();
          } else {
            renderTeamsManagerList();
          }
          showToast('已删除自定义团队');
        } catch (error) {
          if (!error?.reported) showToast(`删除团队失败：${error?.message || error}`, 'error');
        } finally {
          if (delBtn.isConnected) delBtn.disabled = false;
        }
        return;
      }
      const card = e.target.closest('[data-team-select]');
      if (card) {
        const id = card.dataset.teamSelect;
        if (id === state.editingTeamId) return;
        if (!(await confirmDiscardTeamEdits())) return;
        const t = state.presets.find((x) => x.id === id);
        if (t) loadTeamIntoEditor(t, false);
      }
    };
  }

}

function bindAttachments() {
  // Image attachments
  let imagePickerDraft;
  const pickImages = () => {
    imagePickerDraft = composerDraft();
    $('imageFileInput').click();
  };
  $('btnHeroAttach').onclick = pickImages;
  $('btnDockAttach').onclick = pickImages;
  $('imageFileInput').onchange = e => {
    const files = [...e.target.files];
    e.target.value = '';
    return uploadAttachments(files, imagePickerDraft || composerDraft());
  };

  const handlePaste = e => {
    const images = [...(e.clipboardData?.items || [])]
      .filter(item => item.type.startsWith('image/')).map(item => item.getAsFile()).filter(Boolean);
    if (!images.length) return;
    e.preventDefault();
    return uploadAttachments(images);
  };
  $('heroInput').addEventListener('paste', handlePaste);
  $('composerInput').addEventListener('paste', handlePaste);

  const openLightbox = (url, caption = '') => {
    if (!url || !$('imageLightbox')) return;
    $('imageLightboxImg').src = url;
    $('imageLightboxCaption').textContent = caption;
    $('imageLightboxImg').alt = caption;
    $('imageLightbox').hidden = false;
  };
  if ($('btnCloseLightbox')) $('btnCloseLightbox').onclick = closeLightbox;
  if ($('imageLightbox')) {
    $('imageLightbox').onclick = (e) => {
      if (e.target === $('imageLightbox')) closeLightbox();
    };
  }

  document.addEventListener('click', (e) => {
    const rmFile = e.target.closest('[data-remove-file]');
    if (rmFile) { state.pendingFiles.splice(Number(rmFile.dataset.removeFile), 1); renderAttachmentStrips(); workspace.persist(); return; }
    const rmAtt = e.target.closest('[data-remove-att]');
    if (rmAtt) { state.pendingAttachments.splice(Number(rmAtt.dataset.removeAtt), 1); renderAttachmentStrips(); workspace.persist(); return; }
    const lbTrigger = e.target.closest('[data-lightbox-url]');
    if (lbTrigger) {
      openLightbox(lbTrigger.dataset.lightboxUrl || lbTrigger.src, lbTrigger.dataset.lightboxName || lbTrigger.alt || '');
    }
  });

  const bindComposerDragDrop = (cardEl) => {
    if (!cardEl) return;
    cardEl.addEventListener('dragover', (e) => {
      if (e.dataTransfer?.types?.includes('Files')) {
        e.preventDefault();
        cardEl.classList.add('drag-over');
      }
    });
    cardEl.addEventListener('dragleave', (e) => {
      if (!cardEl.contains(e.relatedTarget)) cardEl.classList.remove('drag-over');
    });
    cardEl.addEventListener('drop', async (e) => {
      if (!e.dataTransfer?.files?.length) return;
      e.preventDefault();
      cardEl.classList.remove('drag-over');
      await uploadAttachments([...e.dataTransfer.files]);
    });
  };
  bindComposerDragDrop(document.querySelector('.composer-hero'));
  bindComposerDragDrop(document.querySelector('.composer-docked'));

  // Slash command quick trigger button
  $('btnSlashTrigger').onclick = () => {
    const ta = $('composerInput');
    const previous = shortcutCommand(ta);
    if (previous) ta.setRangeText('', previous.start, previous.end, 'start');
    const pos = ta.selectionStart;
    const prefix = ta.value.slice(0, pos);
    const suffix = ta.value.slice(pos);
    const separator = prefix && !prefix.endsWith('\n') ? '\n' : '';
    shortcutRanges.set(composerDraft(), { prefix, suffix, separator });
    ta.setRangeText(separator + '/', pos, pos, 'end');
    ta.focus();
    updateComposerPopup(ta, $('mentionPopup'), state.mentionDock);
  };
}

function bindWorkbenchControls() {
  // Right Multi-Tab Workbench Controls (p2 Overview + p3 New Tab Launcher)
  $('btnToggleWorkbench').onclick = () => {
    const shell = $('appShell');
    const isCollapsed = shell.classList.contains('drawer-collapsed');
    if (isCollapsed) {
      if (workbench.tabs.length > 0 && workbench.activeTabId) {
        activateWorkbenchTab(workbench.activeTabId, { ensureOpen: true });
      } else {
        const isGroup = state.detail?.conversation?.kind === 'group' || state.draftRoom?.kind === 'group';
        if (isGroup) openWorkbenchTool('members', { allowToggle: false });
        else openWorkbenchNewTab();
      }
    } else {
      shell.classList.add('drawer-collapsed');
      closeWorkbenchPopovers();
      syncDrawerButtons(null);
      renderWorkbenchTabs();
      const inGroup = state.detail?.conversation?.kind === 'group' || state.draftRoom?.kind === 'group';
      if (inGroup) state.userCollapsedDrawerInGroup = true;
    }
  };
  $('btnWbOverview').onclick = (e) => {
    e.stopPropagation();
    workbench.moreOpen = false;
    if ($('wbMorePopover')) $('wbMorePopover').hidden = true;
    workbench.overviewOpen = !workbench.overviewOpen;
    renderWorkbenchOverview();
    renderWorkbenchTabs();
  };
  $('btnWbMore').onclick = (e) => {
    e.stopPropagation();
    workbench.overviewOpen = false;
    if ($('wbOverviewPopover')) $('wbOverviewPopover').hidden = true;
    workbench.moreOpen = !workbench.moreOpen;
    renderWorkbenchMoreMenu();
    renderWorkbenchTabs();
  };
  $('btnWbNewTab').onclick = openWorkbenchNewTab;
  $('wbTabsScroll').onclick = (e) => {
    const closeBtn = e.target.closest('[data-wb-close]');
    if (closeBtn) {
      e.stopPropagation();
      closeWorkbenchTab(closeBtn.dataset.wbClose);
      return;
    }
    const tabEl = e.target.closest('[data-wb-tab]');
    if (tabEl) {
      activateWorkbenchTab(tabEl.dataset.wbTab, { ensureOpen: true });
    }
  };
  $('wbTabsScroll').addEventListener('auxclick', (e) => {
    if (e.button !== 1) return;
    const tabEl = e.target.closest('[data-wb-tab]');
    if (tabEl) {
      e.preventDefault();
      closeWorkbenchTab(tabEl.dataset.wbTab);
    }
  });
  $('wbOverviewPopover').onclick = (e) => {
    const toolBtn = e.target.closest('[data-ov-tool]');
    if (toolBtn) {
      closeWorkbenchPopovers();
      openWorkbenchTool(toolBtn.dataset.ovTool, { allowToggle: false });
      return;
    }
    const fileBtn = e.target.closest('[data-ov-file]');
    if (fileBtn) {
      closeWorkbenchPopovers();
      openPathPreview(fileBtn.dataset.ovFile);
    }
  };
  $('wbMorePopover').onclick = (e) => {
    const actBtn = e.target.closest('[data-wb-more]');
    if (!actBtn) return;
    const act = actBtn.dataset.wbMore;
    closeWorkbenchPopovers();
    if (act === 'close-others' && workbench.activeTabId) {
      workbench.tabs = workbench.tabs.filter((t) => t.id === workbench.activeTabId);
      renderWorkbenchTabs();
    } else if (act === 'close-files') {
      workbench.tabs = workbench.tabs.filter((t) => t.kind !== 'file');
      if (workbench.tabs.length === 0) {
        openWorkbenchNewTab();
      } else if (!workbench.tabs.some((t) => t.id === workbench.activeTabId)) {
        activateWorkbenchTab(workbench.tabs[0].id, { ensureOpen: true });
      } else {
        renderWorkbenchTabs();
      }
    } else if (act === 'reset-width') {
      applyPaneWidths(undefined, null, { persist: true });
      showToast('右侧工作台已恢复默认宽度');
    }
  };
  $('tabNewLauncher').onclick = (e) => {
    const toolBtn = e.target.closest('[data-nt-tool]');
    if (toolBtn) {
      openWorkbenchTool(toolBtn.dataset.ntTool, { allowToggle: false });
      return;
    }
    const fileBtn = e.target.closest('[data-nt-file]');
    if (fileBtn) {
      openPathPreview(fileBtn.dataset.ntFile);
    }
  };
  $('wbNewTabSearch').addEventListener('input', (e) => {
    const q = e.target.value.trim();
    const resBox = $('wbNewTabResults');
    if (!resBox) return;
    const seq = ++workbench.searchSeq;
    resBox.replaceChildren();
    if (!q) {
      resBox.hidden = true;
      return;
    }
    const ws = typeof currentWorkspacePath === 'function' ? currentWorkspacePath() : '';
    const qs = new URLSearchParams({ q, limit: '10' });
    if (ws) qs.set('workspacePath', ws);
    api(`/api/workspace/files?${qs.toString()}`).then((items) => {
      if (seq !== workbench.searchSeq) return;
      if (!Array.isArray(items) || items.length === 0) {
        resBox.hidden = false;
        resBox.innerHTML = `<div style="padding:7px 10px;font-size:12px;color:var(--text-muted);">未找到匹配文件；若输入的是本地路径或 URL，可按回车直接打开</div>`;
        return;
      }
      resBox.hidden = false;
      resBox.innerHTML = items.map((f) => {
        const meta = getRefVisualMeta(f.relativePath, false, false);
        return `<button type="button" class="ov-item" data-nt-file="${escapeHtml(f.relativePath)}" title="${escapeHtml(f.relativePath)}">` +
          `<span class="ov-item-left"><span class="ref-badge ${meta.badgeClass}">${escapeHtml(meta.badgeText)}</span><span class="ov-item-label">${escapeHtml(f.relativePath)}</span></span>` +
          `</button>`;
      }).join('');
    }).catch(() => {});
  });
  $('wbNewTabSearch').addEventListener('keydown', (e) => {
    if (isImeKey(e)) return;
    if (e.key !== 'Enter') return;
    e.preventDefault();
    const q = e.target.value.trim();
    if (!q) return;
    if (/^https?:\/\//i.test(q) || /^localhost:\d+/i.test(q) || /^127\.0\.0\.1:\d+/i.test(q)) {
      loadPreviewUrl(q);
      return;
    }
    const firstHit = $('wbNewTabResults')?.querySelector('[data-nt-file]');
    if (firstHit && !looksLikeInlinePath(q) && !/[\\/]/.test(q)) {
      openPathPreview(firstHit.dataset.ntFile);
    } else {
      openPathPreview(q);
    }
  });

  $('btnBrandHome').onclick = () => clearActiveConversation();
  $('btnBrandHome').addEventListener('keydown', (e) => {
    if (isImeKey(e)) return;
    if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); clearActiveConversation(); }
  });
  $('btnCloseDrawer').onclick = () => {
    $('appShell').classList.add('drawer-collapsed');
    closeWorkbenchPopovers();
    syncDrawerButtons(null);
    renderWorkbenchTabs();
    const inGroup = state.detail?.conversation?.kind === 'group' || state.draftRoom?.kind === 'group';
    if (inGroup) state.userCollapsedDrawerInGroup = true;
  };
  $('btnScrollBottom').onclick = () => {
    const tl = $('timeline');
    tl.scrollTo({ top: tl.scrollHeight, behavior: 'smooth' });
  };
  $('timeline').addEventListener('scroll', updateScrollBottomButton);
  $('timeline').addEventListener('toggle', updateScrollBottomButton, true);
}

function bindModalActions() {
  const tryCloseModal = (modalEl, confirmed = false) => {
    if (!modalEl || modalEl.hidden) return false;
    const id = modalEl.id;
    if (id === 'modalConfirm') {
      resolveConfirmDialog(false);
      return true;
    }
    const teamDirty = id === 'modalTeams' && state.teamEditorDirty;
    const agentsDirty = id === 'modalSettings' && state.dirtyAgentIds.size > 0;
    if (!confirmed && (teamDirty || agentsDirty)) {
      if ($('modalConfirm').hidden) {
        const ask = teamDirty ? confirmDiscardTeamEdits : confirmDiscardAgentEdits;
        ask().then(ok => { if (ok) tryCloseModal(modalEl, true); });
      }
      return true;
    }
    if (id === 'modalTeams') state.teamEditorDirty = false;
    if (id === 'modalSettings') {
      state.dirtyAgentIds.clear();
      applyAppearanceSettings();
    }
    if (modalEl.id === 'modalSummary') cancelSummaryRequest();
    if (id === 'modalSearch') cancelGlobalSearch();
    if (modalEl.id === 'modalArena') {
      ++arenaListRequest;
      ++arenaDetailRequest;
      clearTimeout(state.arenaPollTimer);
    }
    if (modalEl.id === 'modalHopLimit') pendingHopLimitSelect = null;
    modalEl.hidden = true;
    return true;
  };

  // Global keyboard shortcuts (Esc, Ctrl+K, Ctrl+,) & backdrop click-to-close
  document.addEventListener('keydown', (e) => {
    if (isImeKey(e)) return;
    const commandModifier = (e.ctrlKey || e.metaKey) && !e.altKey;
    const modalOpen = document.querySelector('.modal-backdrop:not([hidden])');
    if (modalOpen && commandModifier && ['k', ',', 'f'].includes(e.key.toLowerCase())) {
      e.preventDefault();
      return;
    }
    if (e.key === 'Escape') {
      if ($('imageLightbox') && !$('imageLightbox').hidden) {
        closeLightbox();
        return;
      }
      if ($('workspacePopover') && !$('workspacePopover').hidden) {
        closeWorkspacePopover();
        return;
      }
      if ($('rosterModelPopover') && !$('rosterModelPopover').hidden) {
        closeRosterModelPopover();
        return;
      }
      if (activeCselectPortal) {
        const trigger = activeCselectPortal.trigger;
        closeActiveCselect();
        trigger.focus();
        return;
      }
      $('ideMenu').hidden = true;
      if (modalLayerManager?.tryCloseTop(tryCloseModal)) {
        return;
      }
      if ($('conversationUsageDetails').open) {
        $('conversationUsageDetails').open = false;
        $('conversationUsageDetails').querySelector('summary').focus();
        return;
      }
      if (!$('appShell').classList.contains('drawer-collapsed') && document.activeElement === document.body) {
        $('appShell').classList.add('drawer-collapsed');
        syncDrawerButtons(null);
      }
    } else if (commandModifier && e.shiftKey && e.key.toLowerCase() === 'f') {
      e.preventDefault();
      openSearchModal();
    } else if (commandModifier && !e.shiftKey && e.key.toLowerCase() === 'k') {
      e.preventDefault();
      $('convSearchInput').focus();
      $('convSearchInput').select();
    } else if (commandModifier && !e.shiftKey && e.key === ',') {
      e.preventDefault();
      openSettingsModal('general');
    }
  });

  document.querySelectorAll('.modal-backdrop').forEach((backdrop) => {
    backdrop.addEventListener('mousedown', (e) => {
      if (e.target === backdrop) {
        tryCloseModal(backdrop);
      }
    });
  });

  // Live preview of appearance toggles inside Settings
  $('settingAccentGlow').addEventListener('change', (e) => {
    document.body.classList.toggle('no-glow', !e.target.checked);
  });
  $('settingCompactMessages').addEventListener('change', (e) => {
    document.body.classList.toggle('compact-messages', !!e.target.checked);
  });
  if ($('settingVisualTheme')) {
    $('settingVisualTheme').addEventListener('click', (e) => {
      const btn = e.target.closest('[data-visual-theme]');
      if (!btn) return;
      document.querySelectorAll('#settingVisualTheme [data-visual-theme]').forEach((b) => b.classList.toggle('active', b === btn));
      setVisualTheme(btn.dataset.visualTheme);
    });
  }
  if ($('settingParticleDensity')) {
    $('settingParticleDensity').addEventListener('click', (e) => {
      const btn = e.target.closest('[data-particle-density]');
      if (!btn) return;
      document.querySelectorAll('#settingParticleDensity [data-particle-density]').forEach((b) => b.classList.toggle('active', b === btn));
      setParticleDensity(Number(btn.dataset.particleDensity));
    });
  }

  $('convTitle').onclick = () => {
    if (state.draftRoom) {
      startInlineRename(null, state.draftRoom.title || $('convTitle').textContent, $('convTitle'), true);
      return;
    }
    if (state.activeId && state.detail?.conversation) {
      startInlineRename(state.activeId, state.detail.conversation.title, $('convTitle'), false);
    }
  };

  document.querySelectorAll('[data-close]').forEach((btn) => {
    btn.onclick = () => {
      tryCloseModal($(btn.dataset.close));
    };
  });

  if ($('btnConfirmOk')) $('btnConfirmOk').onclick = () => resolveConfirmDialog(true);
  if ($('btnConfirmCancel')) $('btnConfirmCancel').onclick = () => resolveConfirmDialog(false);

  // Close prompt actions
  $('btnConfirmMinimize').onclick = async () => {
    const remember = $('closeRememberCheckbox').checked;
    $('modalClosePrompt').hidden = true;
    await postJson('/api/system/window/hide-to-tray', { remember });
    if (remember) state.settings.closeAction = 'minimize';
  };
  $('btnConfirmQuit').onclick = async () => {
    const remember = $('closeRememberCheckbox').checked;
    $('modalClosePrompt').hidden = true;
    await postJson('/api/system/window/quit', { remember });
  };

  // Settings modal
  document.querySelectorAll('.settings-nav-item').forEach((btn) => {
    btn.onclick = () => switchSettingsTab(btn.dataset.settingsTab);
  });
  $('btnSaveSettings').onclick = saveSettingsFromModal;
  $('btnOpenDataDir').onclick = () => postJson('/api/system/open-folder', {});
  if ($('cornerVersionTag')) $('cornerVersionTag').onclick = () => openSettingsModal('about');
  if ($('btnUpdatePill')) $('btnUpdatePill').onclick = () => openSettingsModal('about');
  if ($('btnCheckUpdate')) $('btnCheckUpdate').onclick = () => checkAppUpdates({ silent: false });
  $('btnDownloadUpdate').onclick = () => requestUpdate('download');
  if ($('btnApplyUpdate')) {
    $('btnApplyUpdate').onclick = async () => {
      const ver = state.updateState?.latestVersion ? `v${state.updateState.latestVersion}` : '新版本';
      const confirmed = await showConfirmDialog({
        title: `安装更新并重启 (${ver})`,
        message: `确定立即退出并升级到 ${ver} 吗？`,
        detail: '本地数据库、密钥与会话记录保存在数据目录中，升级过程不会丢失个人数据。',
        confirmText: '立即安装并重启'
      });
      if (confirmed) await requestUpdate('apply');
    };
  }
  if ($('btnOpenReleasePage')) {
    $('btnOpenReleasePage').onclick = () => {
      if (state.updateState?.releaseUrl) window.open(state.updateState.releaseUrl, '_blank');
    };
  }
  if ($('btnUpdatePromptPrimary')) $('btnUpdatePromptPrimary').onclick = handleUpdatePromptPrimary;
  if ($('btnUpdatePromptSkip')) $('btnUpdatePromptSkip').onclick = skipCurrentUpdateVersion;
}

function bindConversationTree() {
  // Sidebar workspace tree actions, conversation click / 2-step safe delete / dblclick rename
  $('convScroll').onclick = async (e) => {
    const removeWsBtn = e.target.closest('[data-ws-remove]');
    if (removeWsBtn) {
      e.stopPropagation();
      await removeWorkspaceFromSidebar(removeWsBtn.dataset.wsRemove);
      return;
    }
    const newDirWsBtn = e.target.closest('[data-ws-new-direct]');
    if (newDirWsBtn) {
      e.stopPropagation();
      openDirectDraftRoom(null, newDirWsBtn.dataset.wsNewDirect);
      return;
    }
    const newGrpWsBtn = e.target.closest('[data-ws-new-group]');
    if (newGrpWsBtn) {
      e.stopPropagation();
      const ws = newGrpWsBtn.dataset.wsNewGroup;
      if (state.presets && state.presets.length > 0) {
        openTeamDraftRoom(state.presets[0].id, { preferredWorkspace: ws });
      } else {
        openCreateModal('group', ws);
      }
      return;
    }
    const delBtn = e.target.closest('[data-del-conv]');
    if (delBtn) {
      e.stopPropagation();
      if (delBtn.dataset.confirm !== '1') {
        delBtn.dataset.confirm = '1';
        delBtn.classList.add('confirming');
        delBtn.textContent = '确认?';
        setTimeout(() => {
          if (delBtn.isConnected) {
            delBtn.dataset.confirm = '';
            delBtn.classList.remove('confirming');
            delBtn.textContent = '✕';
          }
        }, 3000);
        return;
      }
      const id = delBtn.dataset.delConv;
      await deleteHistory(id);
      for (const key of pendingMemberFields.keys()) if (key.startsWith(id + ':')) pendingMemberFields.delete(key);
      if (state.activeId === id) clearActiveConversation(id);
      forgetDraft(id);
      state.historyIdx -= state.history.slice(0, state.historyIdx + 1).filter(item => item === id).length;
      state.history = state.history.filter(item => item !== id);
      updateHistoryButtons();
      await loadConversations();
      return;
    }
    const item = e.target.closest('[data-conv-id]');
    const action = e.target.closest('[data-inbox-flag]');
    if (action && item) return inbox.toggle(item.dataset.convId,action.dataset.inboxFlag);
    if (item && !e.target.closest('.rename-inline-input')) {
      await selectConversation(item.dataset.convId);
      return;
    }
    const toggleWsBtn = e.target.closest('[data-toggle-ws]');
    if (toggleWsBtn) {
      const key = toggleWsBtn.dataset.toggleWs.toLowerCase();
      if (collapsedWorkspaces.has(key)) collapsedWorkspaces.delete(key);
      else collapsedWorkspaces.add(key);
      saveCollapsedWorkspaces();
      renderConversationLists();
      return;
    }
    if (e.target.closest('#btnConfirmWsCatCreate')) {
      e.stopPropagation();
      await saveWorkspaceCategory($('wsCatCreateInput')?.value);
      return;
    }
    if (e.target.closest('#btnCancelWsCatCreate')) {
      e.stopPropagation();
      creatingWsCategory = false;
      renderConversationLists();
      return;
    }
    const renameCatBtn = e.target.closest('[data-ws-cat-rename]');
    if (renameCatBtn) {
      e.stopPropagation();
      const catId = renameCatBtn.dataset.wsCatRename;
      const cats = getNormalizedWorkspaceCategories();
      const cat = cats.find((c) => c.id === catId);
      const head = renameCatBtn.closest('.ws-cat-head');
      const nameEl = head?.querySelector('.ws-cat-name');
      if (!cat || cat.isDefault || !nameEl) return;
      const inp = document.createElement('input');
      inp.type = 'text';
      inp.className = 'ws-cat-rename-input';
      inp.value = cat.name;
      inp.maxLength = 30;
      nameEl.replaceWith(inp);
      inp.focus();
      inp.select();
      let done = false;
      const finish = async (save) => {
        if (done) return;
        done = true;
        if (save && inp.value.trim() && inp.value.trim() !== cat.name) {
          await saveWorkspaceCategory(inp.value, catId);
        } else {
          renderConversationLists();
        }
      };
      inp.onclick = (ev) => ev.stopPropagation();
      inp.onkeydown = (ev) => {
        if (isImeKey(ev)) return;
        if (ev.key === 'Enter') { ev.preventDefault(); finish(true); }
        else if (ev.key === 'Escape') { ev.preventDefault(); finish(false); }
      };
      inp.onblur = () => finish(true);
      return;
    }
    const delCatBtn = e.target.closest('[data-ws-cat-del]');
    if (delCatBtn) {
      e.stopPropagation();
      await deleteWorkspaceCategory(delCatBtn.dataset.wsCatDel);
      return;
    }
    const toggleCatBtn = e.target.closest('[data-ws-cat-toggle]');
    if (toggleCatBtn && !e.target.closest('.ws-cat-rename-input')) {
      await toggleWorkspaceCategoryCollapsed(toggleCatBtn.dataset.wsCatToggle);
    }
  };
  $('convScroll').addEventListener('keydown', async (e) => {
    const createInp = e.target.closest('#wsCatCreateInput');
    if (!createInp || isImeKey(e)) return;
    if (e.key === 'Enter') {
      e.preventDefault();
      await saveWorkspaceCategory(createInp.value);
    } else if (e.key === 'Escape') {
      e.preventDefault();
      creatingWsCategory = false;
      renderConversationLists();
    }
  });
  const treeElForDnd = $('workspacesTree');
  if (treeElForDnd) {
    const clearDropIndicators = () => {
      treeElForDnd.querySelectorAll('.drag-over-before, .drag-over-after, .drag-over-into')
        .forEach(el => el.classList.remove('drag-over-before', 'drag-over-after', 'drag-over-into'));
    };
    const clearDragIndicators = () => {
      clearDropIndicators();
      treeElForDnd.querySelector('.is-dragging')?.classList.remove('is-dragging');
    };
    treeElForDnd.addEventListener('dragstart', (e) => {
      if (e.target.closest('button, input, .conv-item')) {
        e.preventDefault();
        return;
      }
      const wsGroup = e.target.closest('.ws-folder-group');
      if (wsGroup) {
        wsDragState = { kind: 'workspace', wsPath: wsGroup.dataset.wsGroup, catId: wsGroup.dataset.wsCatId };
        wsGroup.classList.add('is-dragging');
        if (e.dataTransfer) {
          e.dataTransfer.effectAllowed = 'move';
          e.dataTransfer.setData('text/plain', JSON.stringify(wsDragState));
        }
        return;
      }
      const catHead = e.target.closest('.ws-cat-head[data-ws-cat-drag]');
      if (catHead) {
        wsDragState = { kind: 'category', catId: catHead.dataset.wsCatDrag };
        catHead.closest('.ws-cat-group')?.classList.add('is-dragging');
        if (e.dataTransfer) {
          e.dataTransfer.effectAllowed = 'move';
          e.dataTransfer.setData('text/plain', JSON.stringify(wsDragState));
        }
      }
    });
    // Use the same landing zone for the indicator and the actual drop. The expanded
    // list below a title can be many screens tall and must not move its midpoint.
    const dropTarget = (e, drag) => {
      const category = e.target.closest('.ws-cat-group');
      if (!category) return null;
      const catId = category.dataset.wsCatId;
      if (drag.kind === 'category' && catId === drag.catId) return null;
      const group = drag.kind === 'category' ? category : e.target.closest('.ws-folder-group');
      if (!group) return { element: category, catId, position: 'into' };
      const path = group.dataset.wsGroup;
      if (path && path.toLowerCase() === drag.wsPath.toLowerCase()) return null;
      const title = group.querySelector(path ? '.ws-folder-head' : '.ws-cat-head');
      const rect = title.getBoundingClientRect();
      const position = e.clientY >= rect.top + rect.height / 2 ? 'after' : 'before';
      return { element: group, catId, path, position };
    };
    treeElForDnd.addEventListener('dragover', (e) => {
      if (!wsDragState) return;
      e.preventDefault();
      const target = dropTarget(e, wsDragState);
      if (e.dataTransfer) e.dataTransfer.dropEffect = target ? 'move' : 'none';
      clearDropIndicators();
      if (target) target.element.classList.add('drag-over-' + target.position);
    });
    treeElForDnd.addEventListener('dragleave', (e) => {
      if (!treeElForDnd.contains(e.relatedTarget)) clearDropIndicators();
    });
    treeElForDnd.addEventListener('drop', async (e) => {
      const drag = wsDragState;
      if (!drag) return;
      e.preventDefault();
      e.stopPropagation();
      const target = dropTarget(e, drag);
      clearDragIndicators();
      wsDragState = null;
      if (!target) return;
      const after = target.position === 'after';
      if (drag.kind === 'category') {
        await reorderWorkspaceCategory(drag.catId, target.catId, after);
      } else {
        await moveWorkspaceToCategory(drag.wsPath, target.catId, target.path, after);
      }
    });
    treeElForDnd.addEventListener('dragend', () => {
      clearDragIndicators();
      wsDragState = null;
    });
  }
  $('convScroll').addEventListener('dblclick', (e) => {
    const titleEl = e.target.closest('.conv-item-title');
    const item = e.target.closest('[data-conv-id]');
    if (titleEl && item) {
      const rec = state.conversations.find((x) => x.conversation.id === item.dataset.convId);
      if (rec) startInlineRename(rec.conversation.id, rec.conversation.title, titleEl);
    }
  });
}

function bindRoomCreation() {
  // Presets & Create confirm
  $('createPresetsList').onclick = (e) => {
    const delBtn = e.target.closest('[data-del-preset]');
    if (delBtn) {
      e.stopPropagation();
      deleteCustomPreset(delBtn.dataset.delPreset);
      return;
    }
    const card = e.target.closest('[data-apply-preset]');
    if (card) applyTeamPreset(card.dataset.applyPreset);
  };
  $('btnConfirmCreate').onclick = () => {
    const rawTitle = $('createTitle').value.trim();
    const options = {
      kind: state.createKind,
      titleCustomized: !!rawTitle,
      customized: true,
      workspacePath: $('createWorkspace').value.trim() || state.settings.defaultWorkspace,
      useWorktree: $('createUseWorktree').checked
    };
    if (state.createKind === 'group') {
      const slots = collectRoleSlotsFrom($('createMembersPicker'), 'create').filter(r => r.agentId);
      if (!slots.length) { showToast('请至少配置一个角色', 'error'); return; }
      options.title = rawTitle || '新建协同群聊';
      options.groupMode = $('createGroupMode').value;
      options.maxAutoHops = Number($('createMaxHops').value);
      options.requireStageApproval = !!$('createStageApproval')?.checked;
      options.members = draftRoles(slots, getExecutableAgents());
    } else {
      const checked = [...document.querySelectorAll('input[name="pickAgent"]:checked')];
      if (!checked.length) { showToast('请选择一个智能体', 'error'); return; }
      options.members = checked.map(({ value: agentId }, idx) => {
        const agent = state.agents.find(a => a.id === agentId);
        const selector = CSS.escape(agentId);
        return draftMember(agent, idx, {
          agentId,
          rolePrompt: document.querySelector(`[data-pick-role="${selector}"]`)?.value?.trim(),
          modelOverride: $('createMembersPicker').querySelector(`[data-pick-model="${selector}"]`)?.value
        });
      });
      options.title = rawTitle || `${options.members[0].agentName} 单聊`;
    }
    $('modalCreate').hidden = true;
    startDraft(options);
  };

  $('groupModeSelect').onchange = async () => {
    if (state.draftRoom) {
      state.draftRoom.groupMode = $('groupModeSelect').value;
      state.draftRoom.customized = true;
      renderDraftRoom();
      return;
    }
    if (!state.activeId) return;
    if (!await writeRoomPart('conversation', '', { groupMode: $('groupModeSelect').value })) return;
    renderActiveConversation();
    await loadConversations();
  };
  $('maxHopsSelect').onchange = async () => {
    if (state.draftRoom) {
      state.draftRoom.maxAutoHops = Number($('maxHopsSelect').value);
      state.draftRoom.customized = true;
      renderDraftRoom();
      return;
    }
    if (!state.activeId) return;
    if (!await writeRoomPart('conversation', '', { maxAutoHops: Number($('maxHopsSelect').value) })) return;
    renderActiveConversation();
  };
}

function bindRunControls() {
  $('btnStop').onclick = async () => {
    if (state.activeId) await postJson(`/api/conversations/${state.activeId}/stop`);
  };
  if ($('btnComposerStop')) {
    $('btnComposerStop').onclick = async () => {
      if (!state.activeId) return;
      await postJson(`/api/conversations/${state.activeId}/stop`);
      showToast('已请求停止本轮执行');
    };
  }
  if ($('btnInterjectNow')) {
    $('btnInterjectNow').onclick = () => {
      const ta = $('composerInput');
      if (!state.activeId || !state.isRunning) return;
      closeComposerPopup($('mentionPopup'), state.mentionDock);
      sendFromComposer(ta, 'interject').finally(() => autoGrow(ta));
    };
  }
  if ($('queuedMsgStrip')) {
    $('queuedMsgStrip').onclick = async (e) => {
      const room = state.activeId;
      if (!room) return;
      const interjectBtn = e.target.closest('[data-queue-interject]');
      if (interjectBtn) {
        const qid = interjectBtn.dataset.queueInterject;
        interjectBtn.disabled = true;
        try {
          await postJson(`/api/conversations/${state.activeId}/queue/${encodeURIComponent(qid)}/interject`);
          showToast('已立即插话发送');
        } catch (err) {
          showToast(err.message || '插话失败', 'error');
        } finally {
          interjectBtn.disabled = false;
        }
        return;
      }

      const editBtn = e.target.closest('[data-queue-edit]');
      if (editBtn) {
        const qid = editBtn.dataset.queueEdit;
        const draft = composerDraft();
        const projectPath = workspace.path();
        editBtn.disabled = true;
        try {
          const res = await api(`/api/conversations/${room}/queue/${encodeURIComponent(qid)}`, { method: 'DELETE' });
          if (state.activeId === room && state.detail && Array.isArray(res?.items)) {
            state.detail.queuedMessages = res.items;
            renderQueuedMessages();
          }
          const removed = res?.removed;
          if (removed) {
            const ta = $('composerInput');
            const visible = composerDraft() === draft;
            const prev = visible ? ta.value : draft.text;
            const nextText = prev ? `${removed.content}\n${prev}` : (removed.content || '');
            draft.text = nextText;
            if (Array.isArray(removed.filePaths)) {
              for (const fp of removed.filePaths) {
                if (fp && !draft.files.includes(fp)) draft.files.push(fp);
              }
            }
            if (Array.isArray(removed.attachments)) {
              for (const att of removed.attachments) {
                if (att && !draft.attachments.some((x) => x.id === att.id)) draft.attachments.push(att);
              }
            }
            if (visible) {
              ta.value = nextText;
              renderAttachmentStrips();
              autoGrow(ta);
              ta.focus();
            }
            workspace.saveDraft(projectPath, room, draft, true);
            if (!visible) saveInactiveDraft(room, draft);
            showToast('已撤回至输入框');
          }
        } catch (err) {
          showToast(err.message || '撤回失败', 'error');
        } finally {
          editBtn.disabled = false;
        }
        return;
      }

      const delBtn = e.target.closest('[data-queue-delete]');
      if (delBtn) {
        const qid = delBtn.dataset.queueDelete;
        delBtn.disabled = true;
        try {
          const res = await api(`/api/conversations/${state.activeId}/queue/${encodeURIComponent(qid)}`, { method: 'DELETE' });
          if (state.activeId === room && state.detail && Array.isArray(res?.items)) {
            state.detail.queuedMessages = res.items;
            renderQueuedMessages();
          }
        } catch (err) {
          showToast(err.message || '移除队列失败', 'error');
        } finally {
          delBtn.disabled = false;
        }
      }
    };
  }
}

function bindComposers() {
  const wireComposer = (textarea, popup, mState, sendBtn, isDock = false) => {
    const running = () => isDock && state.isRunning && state.activeId;
    const submit = (interject = false) => {
      closeComposerPopup(popup, mState);
      const mode = interject ? 'interject' : running() ? 'queue' : 'auto';
      return sendFromComposer(textarea, mode).finally(() => autoGrow(textarea));
    };
    sendBtn.onclick = () => submit();
    let resizeFrame;
    textarea.addEventListener('input', () => {
      if (!resizeFrame) resizeFrame = requestAnimationFrame(() => {
        resizeFrame = null;
        if (textarea === composerInput()) autoGrow(textarea);
      });
      persistComposerSession();
      updateComposerPopup(textarea, popup, mState);
    });
    textarea.addEventListener('keydown', (e) => {
      if (isImeKey(e)) return;
      if (e.key === 'Escape') {
        const shortcut = shortcutCommand(textarea);
        if (shortcut || mState.open || mState.search) {
          e.preventDefault();
          e.stopPropagation();
          if (shortcut) {
            textarea.setRangeText('', shortcut.start, shortcut.end, 'end');
            shortcutRanges.delete(composerDraft());
            saveEditedComposer(textarea);
          }
          closeComposerPopup(popup, mState);
          return;
        }
      }
      if (mState.open) {
        if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
          e.preventDefault();
          const step = e.key === 'ArrowDown' ? 1 : -1;
          mState.activeIdx = (mState.activeIdx + step + mState.items.length) % mState.items.length;
          renderComposerPopup(popup, mState);
          return;
        }
        if (e.key === 'Enter' || e.key === 'Tab') {
          e.preventDefault();
          applyPopupChoice(textarea, popup, mState, mState.activeIdx);
          return;
        }
      }
      if (e.key !== 'Enter' || e.isComposing) return;
      const modifier = e.ctrlKey || e.metaKey;
      const interject = running() && modifier && (state.settings.sendOnEnter || e.shiftKey);
      if (!interject && !(state.settings.sendOnEnter ? !e.shiftKey : modifier)) return;
      e.preventDefault();
      submit(!!interject);
    });
    popup.onclick = (e) => {
      const opt = e.target.closest('[data-mention-idx]');
      if (opt) applyPopupChoice(textarea, popup, mState, Number(opt.dataset.mentionIdx));
    };
  };
  wireComposer($('heroInput'), $('heroMentionPopup'), state.mentionHero, $('btnHeroSend'), false);
  wireComposer($('composerInput'), $('mentionPopup'), state.mentionDock, $('btnSend'), true);

  if ($('groupBannerRoster')) {
    $('groupBannerRoster').onclick = (e) => {
      const pill = e.target.closest('[data-roster-idx]');
      if (!pill) return;
      e.stopPropagation();
      const idx = Number(pill.dataset.rosterIdx);
      const isDraft = pill.dataset.rosterIsDraft === '1';
      const member = isDraft ? state.draftRoom?.members?.[idx] : state.detail?.members?.[idx];
      if (!member) return;
      openRosterModelPopover(pill, member, idx, isDraft);
    };
  }
  if ($('rosterModelPopover')) {
    $('rosterModelPopover').onmouseover = (e) => {
      const row = e.target.closest('[data-cascade-model]');
      if (!row || !activeRosterPopState) return;
      const key = row.dataset.cascadeModel;
      if (activeRosterPopState.hoveredKey !== key) {
        activeRosterPopState.hoveredKey = key;
        activeRosterPopState.refreshSub?.();
      }
    };
    $('rosterModelPopover').onclick = async (e) => {
      e.stopPropagation();
      if (e.target.closest('[data-change-executor]') && activeRosterPopState) {
        const memberId = activeRosterPopState.memberId;
        closeRosterModelPopover();
        agentSwitch.open(memberId);
        return;
      }
      const row = e.target.closest('[data-cascade-model]');
      if (row && activeRosterPopState) {
        const key = row.dataset.cascadeModel;
        activeRosterPopState.hoveredKey = key;
        activeRosterPopState.refreshSub?.();
        if (key === '__default__') {
          if (getAgentSupportedEfforts(activeRosterPopState.agent, activeRosterPopState.defHint).levels.length > 0) return;
        } else {
          const grp = activeRosterPopState.groups.find((g) => g.key === key);
          if (grp && grp.efforts.length > 0) return;
        }
        // No submenu choices -> commit directly from submenu button
        const commitBtn = $('rosterModelPopover').querySelector('#modelEffortSubPane [data-pick-model]');
        if (!commitBtn) return;
        commitBtn.click();
        return;
      }

      const btn = e.target.closest('[data-pick-model]');
      if (!btn || !activeRosterPopState) return;
      const popState = activeRosterPopState;
      const modelOverride = btn.dataset.pickModel || '';
      const effortOverride = btn.dataset.pickEffort || '';
      const modelLabel = modelOverride ? modelDisplayName(modelOverride, popState.agent) : '';
      closeRosterModelPopover();

      const effTargetModel = modelOverride || popState.defHint || popState.agent?.defaultModel || popState.agent?.cliDefaultModel || '';
      if (effTargetModel) {
        rememberModelDefaultEffort(popState.agent, effTargetModel, effortOverride || 'auto');
      }

      if (popState.scope === 'hero') {
        const selM = popState.selectEl || $('heroDirectModel');
        if (selM) {
          if (modelOverride && ![...selM.options].some((o) => o.value === modelOverride)) {
            selM.add(new Option(shortModelLabel(modelOverride), modelOverride));
          }
          selM.value = modelOverride;
          state.heroDirectEffort = effortOverride;
          syncCustomSelect(selM);
        }
        const eLabel = effortOverride ? ` · 默认思考强度 ${shortEffortLabel(effortOverride)}` : '';
        showToast(`已设为 ${modelLabel || '默认模型'}${eLabel}`);
        return;
      }

      if (popState.scope === 'direct') {
        const selM = popState.selectEl || $('directChatModelSelect');
        if (selM) {
          if (modelOverride && ![...selM.options].some((o) => o.value === modelOverride)) {
            selM.add(new Option(shortModelLabel(modelOverride), modelOverride));
          }
          selM.value = modelOverride;
        }
        if (state.draftRoom?.members?.[0]) {
          state.draftRoom.members[0].modelOverride = modelOverride;
          state.draftRoom.members[0].reasoningEffortOverride = effortOverride;
          state.draftRoom.customized = true;
          if (selM) syncCustomSelect(selM);
        } else if (popState.memberId && state.detail?.conversation) {
          if (!await writeRoomPart('members', `/members/${popState.memberId}`, { modelOverride, reasoningEffortOverride: effortOverride })) return;
          if (state.detail?.members?.[0]) syncDirectChatSelectors(state.detail.members[0]);
        } else if (selM) {
          syncCustomSelect(selM);
        }
        const eLabel = effortOverride ? ` · 默认思考强度 ${shortEffortLabel(effortOverride)}` : '';
        showToast(`单聊模型已设为 ${modelLabel || '默认模型'}${eLabel}`);
        return;
      }

      const { idx, isDraft, memberId } = popState;
      if (isDraft && state.draftRoom?.members?.[idx]) {
        state.draftRoom.members[idx].modelOverride = modelOverride;
        state.draftRoom.members[idx].reasoningEffortOverride = effortOverride;
        state.draftRoom.customized = true;
        renderDraftRoom();
        const m = state.draftRoom.members[idx];
        const eTxt = effortOverride ? `（默认思考：${shortEffortLabel(effortOverride)}）` : '';
        showToast(`${m.effectiveName || m.agentName} 模型已设为 ${modelLabel || '跟随默认'}${eTxt}`);
        return;
      }
      if (memberId && state.detail?.conversation) {
        if (!await writeRoomPart('members', `/members/${memberId}`, { modelOverride, reasoningEffortOverride: effortOverride })) return;
        renderMentionChips();
        renderMembersPane();
        const m = state.detail.members.find((x) => x.id === memberId);
        const eTxt = effortOverride ? `（默认思考：${shortEffortLabel(effortOverride)}）` : '';
        showToast(`${m?.effectiveName || m?.agentName || '成员'} 已设为 ${modelLabel || '跟随默认'}${eTxt}`);
      }
    };
  }
  $('mentionChips').onclick = (e) => {
    const authWarn = e.target.closest('[data-open-auth-settings]');
    if (authWarn) {
      e.stopPropagation();
      openSettingsModal('agents');
      return;
    }
    const btn = e.target.closest('[data-insert-mention]');
    if (!btn) return;
    const input = $('composerInput');
    input.value += btn.dataset.insertMention;
    saveEditedComposer(input);
    input.focus();
  };
}

function bindTimelineActions() {
  // Timeline message actions: Tool filter, Code toggles/preview, File/Folder/Link Pills, Workspace picker, Draft worktree, Welcome mention, Retry, Edit-resend, Lightbox, Copy, Checkpoint Restore, Fork
  $('timeline').onclick = async (e) => {
    const refNode = e.target.closest('.ref-pill');
    if (refNode) {
      handleRefNodeClick(e, refNode);
      return;
    }
    const jumpNode = e.target.closest('[data-jump-msg]');
    if (jumpNode) {
      jumpToTimelineMessage(jumpNode.dataset.jumpMsg);
      return;
    }
    const pageButton = e.target.closest('[data-history]');
    if (pageButton && state.detail?.messages.length) {
      const direction = pageButton.dataset.history;
      const cursor = direction === 'before' ? state.detail.messages[0].id : state.detail.messages.at(-1).id;
      await loadMessagePage(direction, cursor);
      return;
    }
    const wsBtn = e.target.closest('[data-open-ws-picker]');
    if (wsBtn) {
      e.stopPropagation();
      openWorkspacePopover(wsBtn, wsBtn.dataset.openWsPicker || (state.draftRoom ? 'draft' : 'active'));
      return;
    }
    const wtBtn = e.target.closest('[data-toggle-draft-wt]');
    if (wtBtn && state.draftRoom) {
      state.draftRoom.useWorktree = !state.draftRoom.useWorktree;
      renderDraftRoom();
      return;
    }
    const welcomeRole = e.target.closest('[data-welcome-mention]');
    if (welcomeRole) {
      $('composerInput').value += welcomeRole.dataset.welcomeMention;
      $('composerInput').focus();
      return;
    }
    const usage = e.target.closest('[data-message-usage]');
    if (usage) return openStatsModal(Number(usage.dataset.messageUsage));
    const alternate = e.target.closest('[data-retry-alternate]');
    if (alternate) return workspace.retry(findMsg(Number(alternate.dataset.retryAlternate)));
    const pin = e.target.closest('[data-pin-context], [data-project-requirement]');
    if (pin && state.activeId) {
      const id = state.activeId;
      const requirement = pin.hasAttribute('data-project-requirement');
      const msgId = Number(pin.dataset.pinContext || pin.dataset.projectRequirement);
      const pinned = !(requirement ? state.detail.projectRequirements : state.detail.pins)?.includes(msgId);
      await api(`/api/conversations/${id}/pins/${msgId}?pinned=${pinned}&requirement=${requirement}`, { method: 'PUT' });
      if (state.activeId !== id || !state.detail) return;
      const pins = new Set(state.detail.pins || []);
      const requirements = new Set(state.detail.projectRequirements || []);
      if (pinned) {
        pins.add(msgId);
        if (requirement) requirements.add(msgId);
      } else {
        if (!requirement) pins.delete(msgId);
        requirements.delete(msgId);
      }
      state.detail.pins = [...pins];
      state.detail.projectRequirements = [...requirements];
      renderTimeline('preserve');
      return;
    }
    const retryBtn = e.target.closest('[data-retry-msg]');
    if (retryBtn && state.activeId) {
      await postJson(`/api/conversations/${state.activeId}/messages/${retryBtn.dataset.retryMsg}/retry`);
      showToast('正在重新执行该轮回复…');
      return;
    }
    const editBtn = e.target.closest('[data-edit-resend]');
    if (editBtn) {
      const m = findMsg(Number(editBtn.dataset.editResend));
      if (m) {
        const ta = $('composerInput');
        const content = m.content || '';
        ta.value = ta.value ? `${ta.value}\n\n${content}` : content;
        persistComposerSession();
        ta.focus();
        ta.select();
        autoGrow(ta);
        showToast('已填入输入框，可修改后重新发送');
      }
      return;
    }
    const codeAction = e.target.closest('[data-code-toggle], .btn-preview-code, .btn-copy-code');
    if (codeAction) return handleCodeAction(codeAction);
    const copyMsgBtn = e.target.closest('[data-copy-msg]');
    if (copyMsgBtn) {
      const m = findMsg(Number(copyMsgBtn.dataset.copyMsg));
      if (m) {
        if (await copyText(m.content || '')) showToast('已复制消息文本');
      }
      return;
    }
    const cpBtn = e.target.closest('[data-restore-cp]');
    if (cpBtn) {
      state.pendingCheckpointId = cpBtn.dataset.restoreCp;
      const cp = state.detail?.checkpoints?.find((x) => x.id === state.pendingCheckpointId);
      $('cpConfirmDesc').textContent = `快照 ${cp?.id || ''}（${cp?.summary || '工作区快照'}）`;
      $('modalCheckpoint').hidden = false;
      return;
    }
    const forkBtn = e.target.closest('[data-fork-msg]');
    if (forkBtn && state.activeId) {
      const forked = await postJson(`/api/conversations/${state.activeId}/fork`, { upToMessageId: Number(forkBtn.dataset.forkMsg) });
      await loadConversations();
      await selectConversation(forked.id);
      showToast('已分叉创建新会话');
    }
  };

  $('btnDeleteCp').onclick = async () => {
    const id = state.activeId;
    const cp = state.pendingCheckpointId;
    if (!id || !cp) return;
    const confirmed = await showConfirmDialog({
      title: '回收快照',
      message: '确定回收选中快照吗？',
      detail: '回收后将无法再从此快照还原文件。',
      confirmText: '确认回收',
      danger: true
    });
    if (!confirmed) return;
    await deleteHistory(`${id}/checkpoints/${cp}`);
    if (id !== state.activeId) return;
    state.detail.checkpoints = state.detail.checkpoints.filter(x => x.id !== cp);
    $('modalCheckpoint').hidden = true;
    renderTimeline('preserve');
  };
  $('btnConfirmRestoreCp').onclick = async () => {
    if (!state.activeId || !state.pendingCheckpointId) return;
    const id = state.activeId;
    const revision = roomRevision;
    const selection = selectionVersion;
    const res = await postJson(`/api/conversations/${id}/checkpoints/${state.pendingCheckpointId}/restore`, {
      restoreFiles: $('cpRestoreFiles').checked,
      truncateMessagesAfter: $('cpTruncateMsgs').checked
    });
    if (selection !== selectionVersion || id !== state.activeId) return;
    $('modalCheckpoint').hidden = true;
    if (revision === roomRevision && res.detail) {
      pageVersion++;
      state.detail.hasNewer = false;
      applyRoomSnapshot(res.detail);
    }
    showToast(res.message);
  };
}

function bindRoomTools() {
  $('approvalsBanner').onclick = inbox.handleAction;

  // Members, Tasks, Git, Terminal
  $('btnAddMember').onclick = async () => {
    const pickedId = $('addMemberSelect').value;
    const displayName = $('addMemberDisplayName')?.value.trim() || '';
    const memberHandle = $('addMemberHandle')?.value.trim().replace(/^@+/, '') || '';
    const rolePrompt = $('addMemberRole').value.trim();
    const isModerator = $('addMemberMod').checked;

    if (!state.activeId && state.draftRoom && state.draftRoom.kind === 'group') {
      const ag = state.agents.find((a) => a.id === pickedId);
      if (!ag) return;
      const usedHandles = usedMemberHandles(state.draftRoom.members);
      if (isModerator) state.draftRoom.members.forEach(m => { m.isModerator = false; });
      state.draftRoom.members.push(draftMember(ag, Date.now(), {
        roleTitle: displayName, handle: memberHandle, rolePrompt, isModerator
      }, usedHandles));
      state.draftRoom.customized = true;
      if ($('addMemberDisplayName')) $('addMemberDisplayName').value = '';
      if ($('addMemberHandle')) $('addMemberHandle').value = '';
      $('addMemberRole').value = '';
      $('addMemberMod').checked = false;
      renderDraftRoom();
      showToast(`已添加角色 ${displayName || ag.name}`);
      return;
    }

    if (!state.activeId) return;
    if (!await writeRoomPart('members', `/members`, { agentId: pickedId, displayName, memberHandle, rolePrompt, isModerator }, 'POST')) return;
    if ($('addMemberDisplayName')) $('addMemberDisplayName').value = '';
    if ($('addMemberHandle')) $('addMemberHandle').value = '';
    $('addMemberRole').value = '';
    $('addMemberMod').checked = false;
    renderActiveConversation();
    await loadConversations();
  };
  $('memberList').onclick = async (e) => {
    const draftModBtn = e.target.closest('[data-draft-mod-idx]');
    if (draftModBtn && state.draftRoom) {
      const idx = Number(draftModBtn.dataset.draftModIdx);
      state.draftRoom.members.forEach((m, i) => { m.isModerator = i === idx; });
      state.draftRoom.customized = true;
      renderDraftRoom();
      $('memberList').querySelector(`[data-draft-mod-idx="${idx}"]`)?.focus({ preventScroll: true });
      return;
    }
    const draftDelBtn = e.target.closest('[data-draft-del-idx]');
    if (draftDelBtn && state.draftRoom) {
      if (state.draftRoom.members.length <= 1) { showToast('群聊至少需保留 1 位角色', 'error'); return; }
      const idx = Number(draftDelBtn.dataset.draftDelIdx);
      state.draftRoom.members.splice(idx, 1);
      state.draftRoom.customized = true;
      renderDraftRoom();
      const focusIdx = Math.min(idx, state.draftRoom.members.length - 1);
      $('memberList').querySelector(`[data-draft-del-idx="${focusIdx}"]`)?.focus({ preventScroll: true });
      return;
    }

    if (!state.activeId) return;
    const modBtn = e.target.closest('[data-set-mod]');
    const resetBtn = e.target.closest('[data-reset-sess]');
    const remBtn = e.target.closest('[data-remove-member]');
    if (modBtn) {
      if (!await writeRoomPart('members', `/members/${modBtn.dataset.setMod}`, { isModerator: true })) return;
      renderActiveConversation();
    } else if (resetBtn) {
      if (!await writeRoomPart('members', `/members/${resetBtn.dataset.resetSess}`, { resetSession: true })) return;
      showToast('已重置该成员 CLI 上下文');
    } else if (remBtn) {
      const prefix = `${state.activeId}:${remBtn.dataset.removeMember}:`;
      if (!await writeRoomPart('members', `/members/${remBtn.dataset.removeMember}`, undefined, 'DELETE')) return;
      for (const key of pendingMemberFields.keys()) if (key.startsWith(prefix)) pendingMemberFields.delete(key);
      renderActiveConversation();
      await loadConversations();
    }
  };
  const saveDirtyMemberField = async (input) => {
    const { id, field } = memberTextField(input);
    const key = memberFieldKey(input);
    const edit = pendingMemberFields.get(key);
    if (!edit || edit.value !== input.value) return;
    const changes = field === 'name' ? { displayName: edit.value.trim() } : { rolePrompt: edit.value };
    if (!await writeRoomPart('members', `/members/${id}`, changes)) return;
    if (pendingMemberFields.get(key) !== edit) return;
    pendingMemberFields.delete(key);
    if (field === 'name' && state.detail) refreshMemberSummaryViews(state.detail.conversation, state.detail.members, id);
    showToast(field === 'name' ? '成员角色名已更新' : '成员职责已更新');
  };
  const memberListEl = $('memberList');
  if (!memberFocusBoundLists.has(memberListEl)) {
    memberFocusBoundLists.add(memberListEl);
    memberListEl.addEventListener('focusout', (e) => {
      const input = e.target.closest('[data-name-member], [data-role-member]');
      if (input && !restoringMemberFields && !state.draftRoom) saveDirtyMemberField(input);
    });
  }
  $('memberList').oninput = (e) => {
    const input = e.target.closest('[data-name-member], [data-role-member]');
    if (input) {
      const { id, field } = memberTextField(input);
      const key = memberFieldKey(input);
      const member = state.detail?.members.find(m => m.id === id);
      const base = (field === 'name' ? member?.displayName : member?.rolePrompt) || '';
      if (input.value === base) pendingMemberFields.delete(key);
      else pendingMemberFields.set(key, { value: input.value });
    }
    if (!state.draftRoom) return;
    const draftRoleInp = e.target.closest('[data-draft-role-idx]');
    if (draftRoleInp) {
      updateDraftRolePrompt(draftRoleInp);
      return;
    }
    const draftNameInp = e.target.closest('[data-draft-name-idx]');
    if (draftNameInp) updateDraftMemberName(draftNameInp);
  };
  $('memberList').onchange = async (e) => {
    if (restoringMemberFields) return;
    if (state.draftRoom) {
      const draftNameInp = e.target.closest('[data-draft-name-idx]');
      if (draftNameInp) {
        updateDraftMemberName(draftNameInp);
        refreshMemberSummaryViews(state.draftRoom, state.draftRoom.members);
        return;
      }
      const draftHandleInp = e.target.closest('[data-draft-handle-idx]');
      if (draftHandleInp) {
        const idx = Number(draftHandleInp.dataset.draftHandleIdx);
        const m = state.draftRoom.members[idx];
        if (m) {
          const used = usedMemberHandles(state.draftRoom.members, idx);
          const eff = resolveUniqueHandle(used, draftHandleInp.value, m.agentHandle);
          m.memberHandle = eff;
          m.effectiveHandle = eff;
          state.draftRoom.customized = true;
          draftHandleInp.value = eff;
          const head = draftHandleInp.closest('.member-card')?.querySelector('.member-card-head');
          if (head) head.innerHTML = memberCardHeadHtml(m);
          refreshMemberSummaryViews(state.draftRoom, state.draftRoom.members);
        }
        return;
      }
      const draftAgentSel = e.target.closest('[data-draft-agent-idx]');
      if (draftAgentSel) {
        const m = state.draftRoom.members[Number(draftAgentSel.dataset.draftAgentIdx)];
        const newAg = state.agents.find((a) => a.id === draftAgentSel.value);
        if (m && newAg) {
          Object.assign(m, draftAgentFields(newAg));
          m.modelOverride = '';
          if (!m.displayName) m.effectiveName = newAg.name;
          state.draftRoom.customized = true;
          const card = draftAgentSel.closest('.member-card');
          const modelSel = card?.querySelector('[data-draft-model-idx]');
          if (modelSel) {
            modelSel.innerHTML = buildAgentModelOptionsHtml(newAg, '', false, '跟随智能体默认').html;
            syncCustomSelect(modelSel);
          }
          const capabilities = card?.querySelector('.member-capabilities');
          if (capabilities) capabilities.textContent = agentCapabilities(newAg);
          const head = card?.querySelector('.member-card-head');
          if (head) head.innerHTML = memberCardHeadHtml(m);
          refreshMemberSummaryViews(state.draftRoom, state.draftRoom.members);
        }
        return;
      }
      const draftRoleInp = e.target.closest('[data-draft-role-idx]');
      if (draftRoleInp) {
        updateDraftRolePrompt(draftRoleInp);
        return;
      }
      const draftModelSel = e.target.closest('[data-draft-model-idx]');
      if (draftModelSel) {
        const m = state.draftRoom.members[Number(draftModelSel.dataset.draftModelIdx)];
        if (m) {
          m.modelOverride = draftModelSel.value;
          state.draftRoom.customized = true;
          refreshMemberSummaryViews(state.draftRoom, state.draftRoom.members);
        }
        return;
      }
    }

    if (!state.activeId) return;
    const handleInp = e.target.closest('[data-handle-member]');
    if (handleInp) {
      const clean = handleInp.value.trim().replace(/^@+/, '');
      const memberId = handleInp.dataset.handleMember;
      if (!clean) {
        const m = state.detail?.members.find((item) => item.id === memberId);
        handleInp.value = memberHandle(m);
        return;
      }
      if (!await writeRoomPart('members', `/members/${memberId}`, { memberHandle: clean })) return;
      const m = state.detail?.members.find((item) => item.id === memberId);
      if (handleInp.isConnected && m) handleInp.value = memberHandle(m) || clean;
      if (state.detail) refreshMemberSummaryViews(state.detail.conversation, state.detail.members, memberId);
      showToast(`@别名已更新为 @${clean}`);
      return;
    }
    const agentSel = e.target.closest('[data-member-agent-id]');
    if (agentSel) {
      const memberId = agentSel.dataset.memberAgentId;
      const selectedId = agentSel.value;
      agentSel.value = state.detail.members.find(m => m.id === memberId)?.agentId || '';
      syncCustomSelect(agentSel);
      agentSwitch.open(memberId, { agentId: selectedId });
      return;
    }
    const modelSel = e.target.closest('[data-member-model-id]');
    if (modelSel) {
      const memberId = modelSel.dataset.memberModelId;
      if (!await writeRoomPart('members', `/members/${memberId}`, { modelOverride: modelSel.value })) return;
      refreshMemberSummaryViews(state.detail.conversation, state.detail.members);
      const m = state.detail.members.find((x) => x.id === memberId);
      showToast(`${m?.effectiveName || m?.agentName || '成员'} 本会话模型已设为 ${modelSel.value || '跟随全局默认'}（不影响其他群聊）`);
    }
  };

  $('btnStartDelegate').onclick = async () => {
    if (!state.activeId) return;
    const id = state.activeId;
    $('btnStartDelegate').disabled = true;
    try {
      const dependencies = [...$('taskDependencies').querySelectorAll(':checked')].map(input => input.value);
      await postJson(`/api/conversations/${id}/delegate`, { targetAgentId: $('delegateAgentSelect').value, title: $('delegateTitle').value.trim(),
        prompt: $('delegatePrompt').value.trim(), useWorktree: $('delegateWorktree').checked, dependencies });
      if (state.activeId === id) {
        $('delegateTitle').value = ''; $('delegatePrompt').value = '';
        $('taskDependencies').replaceChildren();
        await refreshActiveConversation();
      }
      await loadConversations();
    } finally { $('btnStartDelegate').disabled = false; }
  };
  $('taskList').onclick = async (e) => {
    const jump = e.target.closest('[data-jump-conv]');
    const cancel = e.target.closest('[data-cancel-task]');
    const step = e.target.closest('[data-step]');
    if (step) return postJson(`/api/tasks/${step.dataset.step}/step?accept=false`);
    if (e.target.closest('[data-accept-task]')) return inbox.handleAction(e);
    if (jump) await selectConversation(jump.dataset.jumpConv);
    else if (cancel) await postJson(`/api/tasks/${cancel.dataset.cancelTask}/cancel`);
  };

  $('btnHandoff').onclick = workspace.handoff;

  $('btnRefreshGit').onclick = loadGitDiff;
  $('btnMergeWorktree').onclick = async () => {
    if (!state.activeId) return;
    const mergedId = state.activeId;
    const targetBranch = review.targetBranch();
    if (!targetBranch) return;
    if (!await showConfirmDialog({ title: '合并并清理工作树', message: `将 ${state.detail.conversation.branchName} 合并到 ${targetBranch}，成功后清理工作树。`, confirmText: '确认合并' }) || mergedId !== state.activeId) return;
    const res = await postJson(`/api/conversations/${mergedId}/git/merge`, { removeAfter: true, targetBranch });
    showToast(res.message);
    if (mergedId !== state.activeId) return;
    await refreshActiveConversation();
    await loadGitDiff();
  };
}

function bindTerminalControls() {
  // Terminal
  document.querySelectorAll('[data-term-cmd]').forEach((btn) => {
    btn.onclick = () => runTerminalCommand(btn.dataset.termCmd);
  });
  $('btnTermRun').onclick = () => runTerminalCommand();
  $('btnTermKill').onclick = async () => {
    const runId = getTerminalSession().runId;
    if (runId) await postJson('/api/terminal/' + runId + '/kill');
  };
  $('termCmdInput').addEventListener('input', () => {
    getTerminalSession().input = $('termCmdInput').value;
  });
  $('termCmdInput').addEventListener('keydown', (e) => {
    if (isImeKey(e)) return;
    if (e.key === 'Enter') { e.preventDefault(); runTerminalCommand(); }
    else if (e.key === 'ArrowUp' && state.termHistory.length > 0) {
      e.preventDefault();
      state.termHistIdx = Math.max(0, state.termHistIdx - 1);
      $('termCmdInput').value = state.termHistory[state.termHistIdx] || '';
      getTerminalSession().input = $('termCmdInput').value;
    } else if (e.key === 'ArrowDown' && state.termHistory.length > 0) {
      e.preventDefault();
      state.termHistIdx = Math.min(state.termHistory.length, state.termHistIdx + 1);
      $('termCmdInput').value = state.termHistory[state.termHistIdx] || '';
      getTerminalSession().input = $('termCmdInput').value;
    }
  });
}

function bindArenaControls() {
  // Arena actions
  if ($('arenaAgentA')) $('arenaAgentA').onchange = syncArenaModelSelects;
  if ($('arenaAgentB')) $('arenaAgentB').onchange = syncArenaModelSelects;
  $('btnStartArena').onclick = async () => {
    const prompt = $('arenaPromptInput').value.trim();
    if (!prompt) { showToast('请输入竞速提示词', 'error'); return; }
    const aId = $('arenaAgentA').value;
    const bId = $('arenaAgentB').value;
    const modelA = $('arenaModelA')?.value || '';
    const modelB = $('arenaModelB')?.value || '';
    if (aId === bId && modelA === modelB && getExecutableAgents().length > 1) {
      showToast('请选择不同智能体，或为同一智能体选择不同模型进行对比', 'error');
      return;
    }
    const run = await postJson('/api/arena/start', {
      conversationId: state.activeId,
      workspacePath: currentWorkspacePath(),
      prompt,
      agentAId: aId,
      agentBId: bId,
      modelA,
      modelB
    });
    state.activeArenaId = run.id;
    await openArenaModal();
    await loadConversations();
  };
  $('arenaHistorySelect').onchange = async (e) => {
    state.activeArenaId = e.target.value || null;
    await refreshArenaDetail();
  };
  $('arenaCheck').onclick = async () => {
    const id = displayedArenaId;
    const commands = $('arenaCommands').value.split('\n').map(c => c.trim()).filter(Boolean);
    if (!commands.length) return showToast('请输入检查命令','error');
    $('arenaCheck').disabled = true;
    $('btnAdoptA').disabled = $('btnAdoptB').disabled = true;
    $('arenaHistorySelect').disabled = true;
    syncCustomSelect($('arenaHistorySelect'));
    $('arenaCheck').textContent = '验证中…';
    try {
      const result = await postJson(`/api/arena/${id}/check`, {commands});
      if (id !== displayedArenaId) return;
      for (const side of ['A','B']) {
        $('arenaChecks' + side).innerHTML = result[side.toLowerCase()].map(c =>
          `<details ${c.exitCode ? 'open' : ''}><summary>${c.exitCode ? `失败（退出码 ${c.exitCode}）` : '通过'} · ${c.durationMs} ms · ${escapeHtml(c.command)}</summary>${c.output ? `<pre class="git-status">${escapeHtml(c.output)}</pre>` : ''}</details>`).join('');
      }
      await refreshArenaDetail();
    } finally {
      $('arenaCheck').textContent = '同时验证 A 和 B';
      $('btnAdoptA').disabled = $('btnAdoptB').disabled = false;
      $('arenaHistorySelect').disabled = false;
      syncCustomSelect($('arenaHistorySelect'));
      if (displayedArenaId === id) $('arenaCheck').disabled = false;
    }
  };
  const adoptSide = async (side) => {
    if (!displayedArenaId || displayedArenaId !== state.activeArenaId) return;
    const id = displayedArenaId;
    const mode = $('adoptionMode').value;
    const targetBranch = $('arenaTarget').dataset.branch;
    if (mode !== 'choose' && !targetBranch) return showToast('当前未检出目标分支','error');
    const message = mode === 'choose' ? '仅记录方案，保留双方工作树。' : `将 ${side} 合并到 ${targetBranch}，${mode === 'cleanup' ? '尝试清理双方工作树' : '保留双方工作树'}。`;
    if (!await showConfirmDialog({title:`采纳方案 ${side}`, message, confirmText:'采纳'}) || displayedArenaId !== id) return;
    const res = await postJson(`/api/arena/${id}/adopt`,
      { side, mergeToMain: mode !== 'choose', cleanupWorktrees: mode === 'cleanup', targetBranch });
    if (displayedArenaId !== id) return;
    $('btnAdoptA').hidden = $('btnAdoptB').hidden = true;
    $('arenaCheck').disabled = true;
    await refreshArenaDetail();
    if (displayedArenaId === id) {
      $('arenaOutcome').textContent = res.message;
      $('arenaOutcome').hidden = false;
    }
  };
  $('btnAdoptA').onclick = () => adoptSide('A');
  $('btnAdoptB').onclick = () => adoptSide('B');
}

function bindSummaryControls() {
  // Summary / PR modal
  $('btnRunSummarize').onclick = async () => {
    const id = state.activeId;
    if (!id || summaryRequest || summarySubmissions.has(id)) return;
    const controller = new AbortController();
    summaryRequest = controller;
    updateSummaryControls();
    try {
      const res = await postJson(`/api/conversations/${id}/summarize`,
        { format: $('summaryFormatSelect').value }, { signal: controller.signal });
      if (summaryRequest === controller && state.activeId === id && !$('modalSummary').hidden)
        $('summaryOutput').value = res.content;
    } catch (error) {
      if (!controller.signal.aborted && !error.reported) showToast('总结生成失败，请重试', 'error');
    } finally {
      if (summaryRequest === controller) {
        summaryRequest = null;
        updateSummaryControls();
      }
    }
  };
  $('btnCopySummary').onclick = async () => {
    if (await copyText($('summaryOutput').value)) showToast('已复制到剪贴板');
  };
  $('btnSummaryToChat').onclick = () => submitSummary('chat');
  $('btnPushGhPr').onclick = () => submitSummary('pr');
}

function bindAgentManager() {
  for (const [id, filter] of [['btnFilterAgentsAll', 'all'], ['btnFilterAgentsInstalled', 'installed']]) {
    $(id).onclick = () => {
      state.agentFilter = filter;
      $('btnFilterAgentsAll').classList.toggle('active', filter === 'all');
      $('btnFilterAgentsInstalled').classList.toggle('active', filter === 'installed');
      renderAgentManagerList();
    };
  }
  $('btnCancelInstall').onclick = () => { state.installAbortCtrl?.abort(); };
  $('btnCloseInstallLog').onclick = () => { $('agentInstallConsole').hidden = true; };

  const quick = $('btnQuickRediscover'), settings = $('btnRediscoverAgents');
  quick.onclick = settings.onclick = async () => {
    quick.disabled = settings.disabled = true;
    showToast('正在探测本机智能体 CLI…');
    try {
      await loadAgents(true);
      await watchDiscovery(true);
    } finally { quick.disabled = settings.disabled = false; }
  };
  const handleAgentManagerClick = async (e) => {
    const pickCmdBtn = e.target.closest('[data-mgr-pick-cmd]');
    if (pickCmdBtn) {
      const id = pickCmdBtn.dataset.mgrPickCmd;
      await pickFile((p) => {
        const inp = document.querySelector(`[data-mgr-cmd="${CSS.escape(id)}"]`);
        if (inp && !$('modalSettings').hidden) {
          inp.value = p;
          inp.dispatchEvent(new Event('input', { bubbles: true }));
        }
      });
      return;
    }
    const toggleKeyBtn = e.target.closest('[data-mgr-toggle-key]');
    if (toggleKeyBtn) {
      togglePasswordVisibility(toggleKeyBtn.closest('[data-mgr-agent]')?.querySelector('[data-mgr-apikey]'), toggleKeyBtn);
      return;
    }
    const installBtn = e.target.closest('[data-mgr-install]');
    if (installBtn) {
      await runCliInstallStream(installBtn.dataset.mgrInstall, false);
      return;
    }
    const upgradeBtn = e.target.closest('[data-mgr-upgrade]');
    if (upgradeBtn) {
      await runCliInstallStream(upgradeBtn.dataset.mgrUpgrade, true);
      return;
    }
    const docsBtn = e.target.closest('[data-mgr-docs]');
    if (docsBtn) {
      window.open(docsBtn.dataset.mgrDocs, '_blank');
      return;
    }
    const loginBtn = e.target.closest('[data-mgr-login]');
    if (loginBtn) {
      const id = loginBtn.dataset.mgrLogin;
      const res = await postJson(`/api/agents/${encodeURIComponent(id)}/login`);
      showToast(res.message || '已打开原生 CLI 登录终端，完成后请点击刷新登录态');
      return;
    }
    const refreshAuthBtn = e.target.closest('[data-mgr-refresh-auth]');
    if (refreshAuthBtn) {
      const id = refreshAuthBtn.dataset.mgrRefreshAuth;
      await postJson(`/api/agents/${encodeURIComponent(id)}/refresh-auth`);
      await loadAgents();
      renderAgentManagerList();
      showToast('已刷新 CLI 安装与登录状态');
      return;
    }
    const refreshModelsBtn = e.target.closest('[data-mgr-refresh-models]');
    if (refreshModelsBtn) {
      const id = refreshModelsBtn.dataset.mgrRefreshModels;
      const isRelayHost = e.currentTarget.id === 'relayManagerList';
      const card = refreshModelsBtn.closest('[data-mgr-agent]');
      if (isRelayHost && state.dirtyAgentIds.has(id) && card) {
        const req = readRelayCardRequest(card, id);
        if (!req) return;
        await runRelayAction({
          button: refreshModelsBtn,
          status: req.status,
          pending: '正在按当前输入预览拉取模型目录…',
          url: '/api/relays/probe-models',
          body: req.body,
          errorStatus: '预览拉取失败',
          errorToast: '刷新模型失败。',
          onResult: (res) => {
            const models = res?.models || [];
            applyRelayModelPreview(req.modelSelect, req.modelInput, models, '使用目录默认模型', true);
            const ok = !!res?.ok;
            const text = ok
              ? `已预览拉取 ${models.length} 个模型（${res.latencyMs}ms），请点击「保存配置」生效`
              : `${res?.status || '未拉取到模型'}`;
            setRelayStatus(req.status, ok ? 'is-ok' : 'is-warn', text);
            showToast(text, ok ? 'info' : 'error');
          }
        });
        return;
      }

      refreshModelsBtn.disabled = true;
      try {
        const updated = await postJson(`/api/agents/${encodeURIComponent(id)}/refresh-models`);
        await loadAgents();
        renderAgentManagerList();
        if (state.detail) renderMembersPane();
        const models = updated?.availableModels ?? [];
        const presetOnly = id === 'deepseek-harness' && !models.some((m) => m.source === 'deepseek-harness-acp');
        showToast(updated?.modelDiscoveryStatus || (presetOnly ? '未获取 Harness ACP 模型目录，当前显示官方预设。' : '模型列表已刷新'));
      } catch (err) {
        showToast(err.message || '刷新模型失败。', 'error');
      } finally {
        refreshModelsBtn.disabled = false;
      }
      return;
    }

    const testRelayBtn = e.target.closest('[data-mgr-test-relay]');
    if (testRelayBtn) {
      const id = testRelayBtn.dataset.mgrTestRelay;
      const req = readRelayCardRequest(testRelayBtn.closest('[data-mgr-agent]'), id);
      if (!req) return;
      await runRelayAction({
        button: testRelayBtn,
        status: req.status,
        pending: '正在测试连接…',
        url: '/api/relays/test-connection',
        body: { ...req.body, model: req.modelInput?.value.trim() || '' },
        errorStatus: '测试连接失败',
        errorToast: '测试连接失败',
        onResult: (res) => {
          workspace.updateRelay(id, res);
          const text = res?.message || (res?.ok ? '连接成功' : '连接失败');
          setRelayStatus(req.status, res?.ok ? 'is-ok' : 'is-err', text);
          showToast(text, res?.ok ? 'info' : 'error');
        }
      });
      return;
    }

    const saveBtn = e.target.closest('[data-mgr-save]');
    const delBtn = e.target.closest('[data-mgr-del]');
    if (saveBtn) {
      const id = saveBtn.dataset.mgrSave;
      const existing = state.agents.find((a) => a.id === id);
      if (!existing) return;
      saveBtn.disabled = true;
      try {
        await saveAgentCardConfig(id, { reloadAfter: true });
        showToast('配置已保存');
      } catch (err) {
        showToast(err.message || '保存配置失败。', 'error');
      } finally {
        saveBtn.disabled = false;
      }
    } else if (delBtn) {
      const id = delBtn.dataset.mgrDel;
      if (e.currentTarget.id === 'relayManagerList') {
        const relayName = state.agents.find(a => a.id === id)?.name || id;
        const confirmed = await showConfirmDialog({
          title: '删除模型提供方',
          message: `确定删除模型提供方「${relayName}」及其已保存的密钥吗？`,
          detail: '删除后无法恢复，引用该提供方的 CLI 角色需重新选择模型。',
          confirmText: '确认删除',
          danger: true
        });
        if (!confirmed) return;
      }
      try {
        await api('/api/agents/' + encodeURIComponent(id), { method: 'DELETE' });
        state.dirtyAgentIds.delete(id);
        workspace.updateRelay(id, null);
        await loadAgents();
        renderAgentManagerList();
        showToast('已删除配置');
      } catch (err) {
        showToast(err.message || '删除失败。', 'error');
      }
    }
  };
  const markAgentCardDirty = (e) => {
    const card = e.target.closest('[data-mgr-agent]');
    if (!card) return;
    agentCardHtmlCache.delete(card);
    const id = card.dataset.mgrAgent;
    state.dirtyAgentIds.add(id);
    if (e.target.matches('[data-mgr-baseurl],[data-mgr-apikey],[data-mgr-clear-key],[data-mgr-model],[data-mgr-model-select],[data-mgr-protocol]')) {
      setRelayStatus(card.querySelector('[data-relay-card-status]'), '', '当前配置未测试');
    }
    const btn = card.querySelector(`[data-mgr-save="${CSS.escape(id)}"]`);
    if (btn) {
      btn.classList.add('agent-save-dirty');
      btn.textContent = '保存配置 *';
    }
  };
  const handleAgentModelChange = (e) => {
    markAgentCardDirty(e);
    const protoSel = e.target.closest('[data-mgr-protocol]');
    if (protoSel) {
      const card = protoSel.closest('[data-mgr-agent]');
      if (card) {
        const pill = card.querySelector('[data-mgr-proto-pill]');
        if (pill) pill.textContent = providerProtocolLabel(protoSel.value);
        const compatEl = card.querySelector('[data-mgr-compat]');
        if (compatEl) compatEl.innerHTML = providerCompatRowHtml(protoSel.value);
      }
      return;
    }
    const sel = e.target.closest('[data-mgr-model-select]');
    if (!sel) return;
    const inp = sel.closest('[data-mgr-agent]')?.querySelector('[data-mgr-model]');
    if (!inp) return;
    if (sel.value === '__custom__') {
      inp.hidden = false;
      inp.focus();
    } else {
      inp.hidden = true;
      inp.value = sel.value;
    }
  };
  for (const host of [$('agentManagerList'), $('relayManagerList')]) {
    host.addEventListener('click', handleAgentManagerClick);
    host.addEventListener('input', markAgentCardDirty);
    host.addEventListener('change', handleAgentModelChange);
  }
}

function bindRelayForm() {
  const form = $('relayForm');
  const resetPreview = () => setRelayStatus($('relayFormStatus'), '', '');
  form.addEventListener('input', resetPreview);
  form.addEventListener('change', resetPreview);
  const validateRelayFormEndpoint = () => {
    const endpoint = $('relayEndpoint');
    const status = $('relayFormStatus');
    let url;
    try { url = new URL(endpoint.value.trim()); } catch {}
    if (!url || !['http:', 'https:'].includes(url.protocol) || url.username || url.password || url.hash) {
      setRelayStatus(status, 'is-err', '请输入有效的 HTTP(S) 端点，密钥请单独填写。');
      endpoint.setAttribute('aria-invalid', 'true');
      endpoint.focus();
      return null;
    }
    endpoint.removeAttribute('aria-invalid');
    return url;
  };

  const runRelayFormAction = async (btnId, { pending, path, extraBody, errorStatus, onResult }) => {
    const url = validateRelayFormEndpoint();
    if (!url) return;
    const status = $('relayFormStatus');
    await runRelayAction({
      button: $(btnId),
      status,
      pending,
      url: `/api/relays/${path}`,
      body: {
        customBaseUrl: url.href,
        customApiKey: $('relayApiKey').value.trim() || null,
        protocol: $('relayProtocol')?.value || 'openai-completions',
        ...extraBody
      },
      errorStatus,
      onResult: (res) => onResult(res, status)
    });
  };

  if ($('btnToggleRelayKey') && $('relayApiKey')) {
    $('btnToggleRelayKey').onclick = () => {
      togglePasswordVisibility($('relayApiKey'), $('btnToggleRelayKey'));
    };
  }

  if ($('relayModelSelect') && $('relayModel')) {
    $('relayModelSelect').addEventListener('change', () => {
      const val = $('relayModelSelect').value;
      if (val === '__custom__') {
        $('relayModel').focus();
      } else {
        $('relayModel').value = val;
      }
    });
    $('relayModel').addEventListener('input', () => {
      const val = $('relayModel').value.trim();
      const sel = $('relayModelSelect');
      if ([...sel.options].some((o) => o.value === val)) sel.value = val;
      else sel.value = val ? '__custom__' : '';
      syncCustomSelect(sel);
    });
  }

  if ($('btnProbeRelayModels')) {
    $('btnProbeRelayModels').onclick = () => runRelayFormAction('btnProbeRelayModels', {
      pending: '正在从 /models 拉取可用模型…',
      path: 'probe-models',
      errorStatus: '拉取模型失败',
      onResult: (res, status) => {
        const models = res?.models || [];
        applyRelayModelPreview($('relayModelSelect'), $('relayModel'), models, '自动使用目录首个模型', false);
        const ok = !!res?.ok;
        const text = ok
          ? `✅ 已拉取 ${models.length} 个模型（${res.latencyMs}ms），可在上方「默认模型」中选择后添加`
          : `⚠️ ${res?.status || '未能拉取模型目录'}`;
        setRelayStatus(status, ok ? 'is-ok' : 'is-warn', text);
      }
    });
  }

  if ($('btnTestRelayConn')) {
    $('btnTestRelayConn').onclick = () => runRelayFormAction('btnTestRelayConn', {
      pending: '正在向模型提供方发送测试请求…',
      path: 'test-connection',
      extraBody: { model: $('relayModel').value.trim() || '' },
      errorStatus: '测试连接失败',
      onResult: (res, status) => {
        const ok = !!res?.ok;
        const text = (ok ? '✅ ' : '❌ ') + (res?.message || (ok ? '连接成功' : '连接失败'));
        setRelayStatus(status, ok ? 'is-ok' : 'is-err', text);
      }
    });
  }

  form.addEventListener('submit', async (e) => {
    e.preventDefault();
    const button = $('btnAddRelay');
    if (button.disabled) return;
    const status = $('relayFormStatus');
    const url = validateRelayFormEndpoint();
    if (!url) return;
    const name = $('relayName').value.trim() || url.hostname;
    const handle = $('relayHandle')?.value.trim().replace(/^@/, '') || '';
    const modelVal = $('relayModel').value.trim();
    button.disabled = true;
    // Editing invalidates the feedback, while the submitted provider still needs to be saved.
    const request = beginRelayAction(status, '正在保存并获取模型目录…');
    try {
      const relay = await postJson('/api/agents', {
        name,
        handle,
        driver: 'OpenAiCompatible',
        protocol: $('relayProtocol')?.value || 'openai-completions',
        customBaseUrl: url.href,
        customApiKey: $('relayApiKey').value.trim(),
        defaultModel: modelVal,
        enabled: true
      });
      if (request.signal.aborted) {
        showToast('已添加 ' + relay.name);
      } else {
        form.reset();
        if ($('relayProtocol')) syncCustomSelect($('relayProtocol'));
        if ($('relayApiKey')) $('relayApiKey').type = 'password';
        if ($('btnToggleRelayKey')) $('btnToggleRelayKey').textContent = '👁';
        if ($('relayModelSelect')) {
          $('relayModelSelect').innerHTML = '<option value="">自动使用目录首个模型</option><option value="__custom__">✎ 手动输入模型 ID…</option>';
          syncCustomSelect($('relayModelSelect'));
        }
        setRelayStatus(
          status,
          relay?.availableModels?.length || relay?.defaultModel ? 'is-ok' : 'is-warn',
          '已添加 ' + relay.name + '。' + (relay.modelDiscoveryStatus || '')
        );
      }
      await loadAgents();
      renderAgentManagerList();
    } catch (err) {
      if (!request.signal.aborted) setRelayStatus(status, 'is-err', err.message || '添加失败，请检查端点后重试。');
    } finally {
      button.disabled = false;
    }
  });
  $('relayEndpoint').addEventListener('input', () => $('relayEndpoint').removeAttribute('aria-invalid'));
  $('btnAddCustomAgent').onclick = async () => {
    const name = $('customName').value.trim();
    const handle = $('customHandle').value.trim();
    const driver = $('customDriver').value;
    const cmd = $('customCmd').value.trim();
    const argsRaw = $('customArgs').value.trim();
    const parts = argsRaw.match(/(?:[^\s"]+|"[^"]*")+/g) || [];
    if ((argsRaw.match(/"/g)?.length || 0) % 2 !== 0) {
      showToast('启动参数中的双引号未闭合', 'error');
      $('customArgs').focus();
      return;
    }
    const commandArgs = parts.map(part => part.replaceAll('"', ''));
    await postJson('/api/agents', {
      name, handle, driver, commandPath: cmd,
      commandArgs,
      color: $('customColor').value.trim() || '#FBBF24', enabled: true
    });
    $('customName').value = ''; $('customHandle').value = ''; $('customCmd').value = ''; $('customArgs').value = '';
    await loadAgents();
    renderAgentManagerList();
    showToast(`已添加 ${name}`);
  };
}

function bindProjectTools() {
  // Feature #1 Rules
  $('btnRulesTabChorus').onclick = () => switchRuleFileTab('CHORUS.md');
  $('btnRulesTabAgents').onclick = () => switchRuleFileTab('AGENTS.md');
  $('btnSaveRuleFile').onclick = saveActiveRuleFile;

  // Feature #4 Prompt Recipes & Library Import/Export
  $('promptSearchInput').addEventListener('input', renderPromptRecipesList);
  $('btnSaveRecipe').onclick = savePromptRecipe;
  $('btnResetRecipeForm').onclick = resetRecipeForm;
  $('btnExportLibrary').onclick = exportLibraryJson;
  $('btnImportLibrary').onclick = () => $('importLibraryFileInput').click();
  $('importLibraryFileInput').onchange = async (e) => {
    const file = e.target.files?.[0];
    if (file) await importLibraryJson(file);
    e.target.value = '';
  };
  $('promptRecipesList').onclick = async (e) => {
    const insBtn = e.target.closest('[data-insert-recipe]');
    if (insBtn) {
      const r = state.recipes.find((x) => x.id === insBtn.dataset.insertRecipe);
      if (!r) return;
      const targetTa = (state.activeId || state.draftRoom) ? $('composerInput') : $('heroInput');
      const cur = targetTa.value;
      targetTa.value = cur ? `${cur.trimEnd()}\n${r.content}` : r.content;
      $('modalPrompts').hidden = true;
      targetTa.focus();
      showToast(`已插入配方「${r.title}」`);
      return;
    }
    const editBtn = e.target.closest('[data-edit-recipe]');
    if (editBtn) {
      const r = state.recipes.find((x) => x.id === editBtn.dataset.editRecipe);
      if (!r) return;
      state.editingRecipeId = r.id;
      $('recipeTitleInput').value = r.title;
      $('recipeCategoryInput').value = r.category || '';
      $('recipeContentInput').value = r.content;
      return;
    }
    const delBtn = e.target.closest('[data-del-recipe]');
    if (delBtn) {
      await api(`/api/prompts/${encodeURIComponent(delBtn.dataset.delRecipe)}`, { method: 'DELETE' });
      await loadRecipes();
      renderPromptRecipesList();
      showToast('已删除配方');
    }
  };

  // Feature #6 Worktree Audit
  $('btnRefreshWtAudit').onclick = openWorktreesModal;
  $('btnPruneOrphanWts').onclick = pruneOrphanWorktrees;
  $('wtAuditList').onclick = async (e) => {
    const jumpBtn = e.target.closest('[data-wt-jump]');
    if (jumpBtn) {
      $('modalWorktrees').hidden = true;
      await selectConversation(jumpBtn.dataset.wtJump);
      return;
    }
    const cleanBtn = e.target.closest('[data-wt-clean]');
    if (cleanBtn) {
      await cleanupSingleWorktree(cleanBtn.dataset.wtClean, cleanBtn.dataset.wtBranch);
    }
  };

  // Feature #7 Global Search
  $('btnRunGlobalSearch').onclick = runGlobalSearch;
  $('searchProject').onchange = runGlobalSearch;
  const searchByRole = e => {
    cancelGlobalSearch();
    if (!e.isComposing) searchDelay = setTimeout(runGlobalSearch, 180);
  };
  $('searchRole').addEventListener('input', searchByRole);
  $('searchRole').addEventListener('compositionend', searchByRole);
  $('globalSearchInput').addEventListener('input', () => {
    cancelGlobalSearch();
    $('globalSearchResults').replaceChildren();
  });
  $('globalSearchInput').addEventListener('keydown', (e) => {
    if (isImeKey(e)) return;
    if (e.key === 'Enter') { e.preventDefault(); runGlobalSearch(); }
  });
  $('globalSearchResults').onclick = (e) => {
    const item = e.target.closest('[data-hit-conv]');
    if (!item) return;
    inbox.beforeSearch();
    jumpToSearchHit(item.dataset.hitConv, Number(item.dataset.hitMsg));
  };

  // Feature #8 Dev Port Monitor & Preview
  $('btnRefreshPorts').onclick = loadDevPorts;
  $('btnToggleWideDrawer').onclick = toggleWideDrawer;
  $('btnPreviewGo').onclick = () => loadPreviewUrl();
  $('previewUrlInput').addEventListener('keydown', (e) => {
    if (isImeKey(e)) return;
    if (e.key === 'Enter') { e.preventDefault(); loadPreviewUrl(); }
  });
  $('btnPreviewExternal').onclick = () => {
    const url = $('previewUrlInput').value.trim();
    if (!url) { showToast('请先选择或输入预览地址', 'error'); return; }
    openExternalResource(/^https?:\/\//i.test(url) ? url : `http://${url}`, 'url');
  };
  $('previewPortChips').onclick = (e) => {
    const chip = e.target.closest('[data-port-url]');
    if (!chip) return;
    document.querySelectorAll('.port-chip').forEach((c) => c.classList.remove('active'));
    chip.classList.add('active');
    loadPreviewUrl(chip.dataset.portUrl);
  };
}

function bindFilePreviewControls() {
  // Unified File / Folder Preview & Context Menu
  $('timeline').addEventListener('contextmenu', (e) => {
    const refNode = e.target.closest('.ref-pill');
    if (refNode) handleRefNodeContextMenu(e, refNode);
  });
  $('previewFileHeader').onclick = async (e) => {
    const crumb = e.target.closest('[data-crumb-path]');
    if (crumb) {
      await openPathPreview(crumb.dataset.crumbPath, { inCurrentTab: true });
      return;
    }
    const option = e.target.closest('[data-preview-mode], [data-preview-zoom]');
    if (!option || !previewState.currentData) return;
    const mode = option.hasAttribute('data-preview-mode');
    const key = mode ? 'viewMode' : 'imageZoom';
    previewState[key] = mode ? option.dataset.previewMode : option.dataset.previewZoom;
    const tab = getActiveWorkbenchTab();
    if (tab?.kind === 'file') tab[key] = previewState[key];
    renderLocalPreviewHeader();
    renderLocalPreviewBody();
  };
  $('btnPreviewOpenExternal').onclick = () => {
    if (previewState.currentData?.fullPath) openExternalResource(previewState.currentData.fullPath, 'default', { line: previewState.currentData.startLine });
  };
  $('btnPreviewReveal').onclick = () => {
    if (previewState.currentData?.fullPath) openExternalResource(previewState.currentData.fullPath, 'reveal');
  };
  $('btnPreviewOpenVscode').onclick = () => {
    if (previewState.currentData?.fullPath) openExternalResource(previewState.currentData.fullPath, 'ide', { tool: 'vscode', line: previewState.currentData.startLine });
  };
  $('btnPreviewCopyPath').onclick = async () => {
    const cur = previewState.currentData;
    if (cur?.isInlineSnippet && cur.textContent && await copyText(cur.textContent)) {
      showToast('已复制代码源码');
    } else if (cur?.fullPath && await copyText(cur.fullPath)) {
      showToast('已复制完整路径');
    }
  };
  $('btnPreviewRefreshFile').onclick = () => {
    if (previewState.currentPath) openPathPreview(previewState.currentPath, { keepMode: true, inCurrentTab: true });
  };
  $('btnPreviewCloseFile').onclick = () => {
    if (workbench.activeTabId) closeWorkbenchTab(workbench.activeTabId);
    else closeFilePreviewMode();
  };

  $('previewFileViewport').addEventListener('click', async (e) => {
    const codeAction = e.target.closest('[data-code-toggle], .btn-preview-code, .btn-copy-code');
    if (codeAction) return handleCodeAction(codeAction);
    const crumb = e.target.closest('[data-crumb-path]');
    if (crumb) {
      openPathPreview(crumb.dataset.crumbPath, { inCurrentTab: true });
      return;
    }
    if (e.target.closest('[data-ctx-external-current]') && previewState.currentData?.fullPath) {
      openExternalResource(previewState.currentData.fullPath, 'default', { line: previewState.currentData.startLine });
      return;
    }
    if (e.target.closest('[data-ctx-reveal-current]') && previewState.currentData?.fullPath) {
      openExternalResource(previewState.currentData.fullPath, 'reveal');
      return;
    }
    const refNode = e.target.closest('.ref-pill, .dir-entry');
    if (refNode) handleRefNodeClick(e, refNode);
  });
  $('previewFileViewport').addEventListener('contextmenu', (e) => {
    const refNode = e.target.closest('.ref-pill, .dir-entry');
    if (refNode) handleRefNodeContextMenu(e, refNode);
  });
  $('previewFileViewport').addEventListener('input', (e) => {
    if (e.target.id === 'previewDirFilterInput' && previewState.currentData?.kind === 'directory') {
      previewState.dirFilter = e.target.value;
      const curTab = getActiveWorkbenchTab();
      if (curTab && curTab.kind === 'file') curTab.dirFilter = previewState.dirFilter;
      const { listHtml, countText } = buildDirectoryListHtml(previewState.currentData, previewState.dirFilter);
      const listEl = $('previewFileViewport').querySelector('.dir-list');
      const countEl = $('previewFileViewport').querySelector('.dir-count');
      if (listEl) listEl.innerHTML = listHtml;
      if (countEl) countEl.textContent = countText;
    }
  });
  document.addEventListener('click', (e) => {
    const usage = $('conversationUsageDetails');
    if (usage.open && !usage.contains(e.target)) usage.open = false;
    const effPop = $('effortPopover');
    if (effPop && !effPop.hidden && !effPop.contains(e.target) && !e.target.closest('[data-open-effort]')) {
      closeEffortPopover();
    }
    const permPop = $('permPopover');
    if (permPop && !permPop.hidden && !permPop.contains(e.target) && !e.target.closest('[data-toggle-perm]')) {
      closePermPopover();
    }
    const menu = $('refContextMenu');
    if (menu && !menu.hidden && !menu.contains(e.target)) closeRefContextMenu();
    const ov = $('wbOverviewPopover');
    const mp = $('wbMorePopover');
    if (ov && !ov.hidden && !ov.contains(e.target) && !$('btnWbOverview')?.contains(e.target)) {
      closeWorkbenchPopovers();
    } else if (mp && !mp.hidden && !mp.contains(e.target) && !$('btnWbMore')?.contains(e.target)) {
      closeWorkbenchPopovers();
    }
  });
  document.addEventListener('keydown', (e) => {
    if (e.key === 'Escape') {
      closeEffortPopover();
      closePermPopover();
      closeRefContextMenu();
      closeWorkbenchPopovers();
    }
  });
  window.addEventListener('blur', () => {
    closeRefContextMenu();
    closeWorkbenchPopovers();
  });
}

const thinkingTrace = createThinkingTrace({ state, api: (...args) => api(...args), findMsg, getExecutableAgents,
  buildAgentModelOptionsHtml, classifyToolCall, renderToolRefs, paintMarkdown, escapeHtml });
const failoverSettings = createFailoverSettings({ state, escapeHtml, getExecutableAgents });
const agentSwitch = createAgentSwitch({ state, api: (...args) => api(...args), escapeHtml, showToast,
  getExecutableAgents, buildAgentModelOptionsHtml, getAgentSupportedEfforts, refreshActiveConversation, loadConversations });
const inbox = initInbox({ state, $, api, escapeHtml, showToast, loadConversations, renderConversationLists, updateSidebarActivity,
  selectConversation, jumpToSearchHit, openWorkbenchTool, basename });
const review = initReview({ state, $, api, escapeHtml, showToast, showConfirmDialog });
const workspace = initWorkspace({ state, $, api, persistSettings, escapeHtml, showToast, showConfirmDialog, syncCustomSelect,
  buildAgentModelOptionsHtml, loadConversations, selectConversation, renderHeroState, renderAttachmentStrips,
  normalizeSessionDraft, composerInput, composerDraft, updatePermissionPills });
window.addEventListener('beforeunload', persistComposerSession);
restoreComposerSession();
init();
