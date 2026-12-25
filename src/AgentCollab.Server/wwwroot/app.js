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
  REASONING_ORDER, encodeProviderModelRoute, isAntigravityAgent, normalizeEffortId,
  parseProviderModelRoute, resolveModelEfforts, splitModelEffortSuffix
} from './model-efforts.js';
import { createFailoverSettings } from './agent-failover.js';

let dispatchHub = null;

function jumpToTimelineMessage(msgId) {
  const el = document.querySelector(`#timeline [data-msg-id="${CSS.escape(String(msgId))}"]`);
  if (!el) return;
  el.scrollIntoView({ behavior: 'smooth', block: 'center' });
  el.classList.remove('jump-highlight');
  void el.offsetWidth;
  el.classList.add('jump-highlight');
  setTimeout(() => el.classList.remove('jump-highlight'), 1800);
}

const DEFAULT_TEAM_ROLE_CATALOG = [
  {
    key: 'lead',
    title: '主持分工',
    defaultHandle: 'lead',
    stage: 0,
    stageLabel: '主持调度',
    defaultPrompt: '负责理解需求、拆解步骤、按阶段调度团队成员推进，并汇总最终交付；不要直接大面积编写业务代码。先安排调研/设计或开发落地，待实现完成后再安排审查与测试；全部验收完成后在末尾写 <<<DONE>>>。',
    defaultIsModerator: true
  },
  {
    key: 'pm',
    title: '产品需求',
    defaultHandle: 'pm',
    stage: 1,
    stageLabel: '规划与设计',
    defaultPrompt: '负责澄清用户场景、需求边界、验收标准与交互流程，输出简洁明确的需求清单与验收要点，便于设计与开发直接落地。',
    defaultIsModerator: false
  },
  {
    key: 'architect',
    title: '架构调研',
    defaultHandle: 'architect',
    stage: 1,
    stageLabel: '规划与设计',
    defaultPrompt: '先通读代码库与模块依赖，梳理影响面、数据流与潜在风险，输出清晰、低风险的技术实现方案与改动清单。',
    defaultIsModerator: false
  },
  {
    key: 'designer',
    title: 'UI / 交互设计',
    defaultHandle: 'designer',
    stage: 1,
    stageLabel: '规划与设计',
    defaultPrompt: '负责界面布局、视觉层级、交互流程与状态反馈设计，沿用项目整体设计风格，给出清晰可落地的布局与样式规范。',
    defaultIsModerator: false
  },
  {
    key: 'coder',
    title: '代码实现',
    defaultHandle: 'coder',
    stage: 2,
    stageLabel: '开发与落地',
    defaultPrompt: '专注按方案高质量编码实现与缺陷修复，保持代码简洁并与项目规范一致；完成后清晰列出改动文件、核心实现与自测结果，并交由下一阶段审查或汇报主持。',
    defaultIsModerator: false
  },
  {
    key: 'frontend',
    title: '前端开发',
    defaultHandle: 'frontend',
    stage: 2,
    stageLabel: '开发与落地',
    defaultPrompt: '负责布局、排版、配色、视觉层级与交互反馈，兼顾响应式与可访问性；沿用项目设计风格，按约定与后端接口联调并在实际页面验证效果。',
    defaultIsModerator: false
  },
  {
    key: 'backend',
    title: '后端开发',
    defaultHandle: 'backend',
    stage: 2,
    stageLabel: '开发与落地',
    defaultPrompt: '负责业务规则、接口契约、数据模型与持久化实现；明确输入校验、错误处理、事务与并发边界，用测试验证核心逻辑并与前端联调。',
    defaultIsModerator: false
  },
  {
    key: 'devops',
    title: '运维部署',
    defaultHandle: 'devops',
    stage: 2,
    stageLabel: '开发与落地',
    defaultPrompt: '负责构建脚本、打包发布、CI/CD 流水线、环境配置与运行排障，确保变更可重复构建并安全上线。',
    defaultIsModerator: false
  },
  {
    key: 'reviewer',
    title: '代码审查',
    defaultHandle: 'reviewer',
    stage: 3,
    stageLabel: '审查与验收',
    defaultPrompt: '专注审查实际已落盘的代码改动、边界条件、并发安全、架构合理性与构建测试；发现问题给出具体文件与修改建议并打回对应开发修改，验证通过后向主持汇报。',
    defaultIsModerator: false
  },
  {
    key: 'qa',
    title: '测试验证',
    defaultHandle: 'qa',
    stage: 3,
    stageLabel: '审查与验收',
    defaultPrompt: '编写或补全单元测试、集成测试与端到端回归测试，执行验证并排查边界问题；定位缺陷后明确反馈给对应开发修复，全部通过后向主持汇报。',
    defaultIsModerator: false
  }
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
  systemInfo: { isDesktop: false, dataDir: '', dbPath: '', userProfileDir: '', version: '0.1.53' },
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

function isModelProvider(agent) {
  return agent?.driver === 'OpenAiCompatible';
}

function getExecutableAgents() {
  return state.agents.filter((a) => a.installed && a.enabled && !isModelProvider(a));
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
  const norm = normalizeProviderProtocol(protocol);
  if (norm === 'openai-responses') return 'OpenAI Responses';
  if (norm === 'anthropic-messages') return 'Anthropic Messages';
  if (norm === 'gemini') return 'Gemini API';
  return 'OpenAI Chat';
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
    if (!clean || seen.has(clean.toLowerCase())) return;
    seen.add(clean.toLowerCase());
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

function escapeHtml(s) {
  return String(s ?? '')
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;');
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

  let src = String(text).replace(/```([a-zA-Z0-9_-]*)\r?\n([\s\S]*?)```/g, (_, lang, code) => stashCodeBlock(lang, code));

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
    const codeMatch = line.match(/^\u0000CODE(\d+)\u0000$/);
    if (codeMatch) {
      if (inList) { html.push('</ul>'); inList = false; }
      html.push(buildCodeBlockHtml(codeBlocks[Number(codeMatch[1])]));
      continue;
    }

    if (/^###\s+/.test(line)) {
      if (inList) { html.push('</ul>'); inList = false; }
      html.push(`<h4>${line.replace(/^###\s+/, '')}</h4>`);
    } else if (/^##\s+/.test(line)) {
      if (inList) { html.push('</ul>'); inList = false; }
      html.push(`<h3>${line.replace(/^##\s+/, '')}</h3>`);
    } else if (/^>\s?/.test(line)) {
      if (inList) { html.push('</ul>'); inList = false; }
      html.push(`<blockquote>${line.replace(/^>\s?/, '')}</blockquote>`);
    } else if (/^[-*]\s+/.test(line)) {
      if (!inList) { html.push('<ul>'); inList = true; }
      html.push(`<li>${line.replace(/^[-*]\s+/, '')}</li>`);
    } else if (line.trim() === '') {
      if (inList) { html.push('</ul>'); inList = false; }
    } else {
      if (inList) { html.push('</ul>'); inList = false; }
      html.push(`<p>${line}</p>`);
    }
  }
  if (inList) html.push('</ul>');

  let out = html.join('');
  out = out.replace(/\u0000TOK(\d+)\u0000/g, (_, idx) => inlineTokens[Number(idx)] ?? '');
  out = out.replace(/\u0000CODE(\d+)\u0000/g, (_, idx) => buildCodeBlockHtml(codeBlocks[Number(idx)]));
  return out;
}

// ---- Universal Custom Obsidian Select (cselect) ----

const customSelectRegistry = new WeakMap();
let activeCselectPortal = null;
let modalLayerManager = null;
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
  if (selectEl.id === 'heroDirectModel') {
    const agent = state.agents.find((a) => a.id === $('heroDirectAgent')?.value);
    const eff = state.heroDirectEffort || getRememberedModelEffort(agent, selectEl.value || agent?.defaultModel || agent?.cliDefaultModel || '');
    if (eff) displayLabel = `${displayLabel} · ${shortEffortLabel(eff)}`;
  } else if (selectEl.id === 'directChatModelSelect') {
    const m = state.draftRoom?.members?.[0] || state.detail?.members?.[0];
    const agent = state.agents.find((a) => a.id === (m?.agentId || $('directChatAgentSelect')?.value));
    const eff = m?.reasoningEffortOverride || getRememberedModelEffort(agent, m?.modelOverride || selectEl.value || agent?.defaultModel || agent?.cliDefaultModel || '');
    if (eff) displayLabel = `${displayLabel} · ${shortEffortLabel(eff)}`;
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
        const matches = !q || item.searchText.includes(q);
        item.btn.hidden = !matches;
      }
      for (const grp of groupHeaders) {
        grp.el.hidden = !grp.btns.some((b) => !b.hidden);
      }
    });
    searchInp.setAttribute('aria-label', '筛选选项');
    menu.appendChild(searchInp);
  }

  let lastGroup = null;
  let currentGroupEntry = null;
  opts.forEach((opt) => {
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
    btn.setAttribute('role', 'option');
    btn.setAttribute('aria-selected', String(isSelected));
    btn.innerHTML = `<span>${escapeHtml(opt.textContent)}</span>` +
      (isSelected ? `<span class="cselect-check">✓</span>` : '');
    btn.onclick = (e) => {
      e.stopPropagation();
      closeActiveCselect();
      rec.trigger.focus();
      if (opt.value === CUSTOM_HOPS_VALUE) {
        openHopLimitCustom(selectEl);
        return;
      }
      selectEl.value = opt.value;
      selectEl.dispatchEvent(new Event('change', { bubbles: true }));
      syncCustomSelect(selectEl);
    };
    list.appendChild(btn);
    if (currentGroupEntry) currentGroupEntry.btns.push(btn);
    optBtns.push({ btn, searchText: `${opt.textContent || ''} ${opt.value || ''} ${parentGroup?.label || ''}`.toLowerCase() });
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
    const choices = optBtns.map(item => item.btn).filter(btn => !btn.hidden && !btn.disabled);
    if (!choices.length) return;
    if (e.key === 'Enter' && e.target === searchInp) {
      e.preventDefault();
      choices[0].click();
      return;
    }
    const index = choices.indexOf(document.activeElement);
    let next;
    if (e.key === 'ArrowDown') next = (index + 1) % choices.length;
    else if (e.key === 'ArrowUp') next = index <= 0 ? choices.length - 1 : index - 1;
    else if (e.target !== searchInp && e.key === 'Home') next = 0;
    else if (e.target !== searchInp && e.key === 'End') next = choices.length - 1;
    else return;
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
    trigger.title = selectEl.title || '';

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

let discoveryTimer;
async function watchDiscovery() {
  clearTimeout(discoveryTimer);
  try {
    const status = await api('/api/agents/discovery-status');
    const wasPending = !!state.discoveryPending?.length;
    state.discoveryPending = status.pending || [];
    const label = status.error ? '探测失败，可在设置中重试。' :
      state.discoveryPending.length ? '正在探测 ' + state.discoveryPending.join('、') : '';
    $('probeStatus').textContent = label;
    if (label) $('heroReadyStatus').textContent = label;
    if (state.discoveryPending.length) discoveryTimer = setTimeout(watchDiscovery, 900);
    else if (wasPending || state.systemInfo.isDesktop && !state.initialDiscoveryRead) {
      state.initialDiscoveryRead = true;
      await loadAgents();
      if (!$('modalSettings').hidden && !state.dirtyAgentIds.size) renderAgentManagerList();
    }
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
    else if (st === 'error') titleEl.textContent = '更新下载未完成';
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

async function checkAppUpdates({ silent = false, allowStartupPrompt = false } = {}) {
  try {
    if (!silent && state.updateState) renderUpdateState({ ...state.updateState, status: 'checking', message: '正在检查 GitHub 最新版本…' });
    const snap = await api('/api/update/check', { method: 'POST' });
    renderUpdateState(snap);
    if (allowStartupPrompt) maybeOpenStartupUpdatePrompt(snap);
    if (snap?.status === 'downloading') pollUpdateDownload();
    if (!silent) {
      if (snap?.status === 'available') showToast(`发现新版本 v${snap.latestVersion}`);
      else if (snap?.status === 'ready') showToast(`新版本 v${snap.latestVersion} 已下载就绪`);
      else if (snap?.status === 'up_to_date') showToast(snap.message || '当前已是最新版本');
      else if (snap?.status === 'error') showToast(snap.error || '检查更新失败', 'error');
    }
    return snap;
  } catch (err) {
    if (allowStartupPrompt) maybeOpenStartupUpdatePrompt(null);
    if (!silent) showToast(err?.message || '检查更新失败', 'error');
    return null;
  }
}

async function startUpdateDownload() {
  try {
    const snap = await api('/api/update/download', { method: 'POST' });
    renderUpdateState(snap);
    if (snap?.status === 'downloading') pollUpdateDownload();
    else if (snap?.status === 'error') showToast(snap.error || '下载更新失败', 'error');
    return snap;
  } catch (err) {
    showToast(err?.message || '下载更新失败', 'error');
    return null;
  }
}

async function applyUpdateInstall() {
  try {
    const snap = await api('/api/update/apply', { method: 'POST' });
    renderUpdateState(snap);
    return snap;
  } catch (err) {
    showToast(err?.message || '安装更新失败', 'error');
    return null;
  }
}

function handleUpdatePromptPrimary() {
  const primary = $('btnUpdatePromptPrimary');
  if (!primary || primary.disabled) return;
  const action = primary.dataset.updateAction;
  if (action === 'download') startUpdateDownload();
  else if (action === 'apply') applyUpdateInstall();
  else checkAppUpdates();
}

function skipCurrentUpdateVersion() {
  const version = state.updateState?.latestVersion;
  if (!version) return;
  skipUpdateVersion(version);
  const modal = $('modalUpdatePrompt');
  if (modal) modal.hidden = true;
  syncUpdateAttentionDots();
}

function pollUpdateDownload() {
  if (updatePollTimer) clearTimeout(updatePollTimer);
  updatePollTimer = setTimeout(async () => {
    updatePollTimer = null;
    try {
      const snap = await api('/api/update/status');
      renderUpdateState(snap);
      if (snap?.status === 'downloading') {
        pollUpdateDownload();
      } else if (snap?.status === 'ready') {
        showToast(`v${snap.latestVersion} 下载校验完成，可在「关于与存储」中安装并重启`);
      } else if (snap?.status === 'error') {
        showToast(snap.error || '下载更新失败', 'error');
      }
    } catch {
      if (state.updateState?.status === 'downloading') pollUpdateDownload();
    }
  }, 400);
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
    if (st !== 'downloading' && st !== 'applying') {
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

function renderTeamQuickList() {
  const el = $('teamQuickList');
  if (!el) return;
  if (!state.presets || state.presets.length === 0) {
    el.innerHTML = '<div class="rc-desc" style="padding:4px 2px;">暂无团队，点击右上角创建</div>';
    return;
  }
  el.innerHTML = state.presets.map((t) => {
    const iconsHtml = (t.roles || []).slice(0, 3).map((r) => {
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
  if (!agent) {
    stripEl.hidden = true;
    stripEl.innerHTML = '';
    return;
  }
  const isRelay = agent.driver === 'OpenAiCompatible';
  const missingModel = isRelay && !String(agent.defaultModel || agent.cliDefaultModel || '').trim() && !(agent.availableModels?.length);
  if (!isRelay && agent.authStatus !== 'logged_out' && !missingModel) {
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
let wsCatSaveQueue = Promise.resolve();
let wsCatPendingSaves = 0;

function getNormalizedWorkspaceCategories() {
  const raw = Array.isArray(state.settings?.workspaceCategories) ? state.settings.workspaceCategories : [];
  const cats = [];
  const seenIds = new Set();
  const seenPaths = new Set();
  let defaultCat = null;

  for (const item of raw) {
    if (!item) continue;
    const isDefault = !!item.isDefault || String(item.id || '').trim().toLowerCase() === DEFAULT_WS_CATEGORY_ID;
    const id = isDefault ? DEFAULT_WS_CATEGORY_ID : String(item.id || '').trim();
    const name = isDefault ? DEFAULT_WS_CATEGORY_NAME : String(item.name || '').trim();
    if (!id || (!isDefault && !name)) continue;
    if (seenIds.has(id.toLowerCase())) continue;
    seenIds.add(id.toLowerCase());

    const paths = [];
    for (const p of (Array.isArray(item.workspacePaths) ? item.workspacePaths : [])) {
      const clean = String(p || '').trim();
      if (!clean) continue;
      const key = clean.toLowerCase();
      if (seenPaths.has(key)) continue;
      seenPaths.add(key);
      paths.push(clean);
    }

    const cat = { id, name, isDefault, collapsed: !!item.collapsed, workspacePaths: paths };
    if (isDefault) defaultCat = cat;
    cats.push(cat);
  }

  if (!defaultCat) {
    defaultCat = { id: DEFAULT_WS_CATEGORY_ID, name: DEFAULT_WS_CATEGORY_NAME, isDefault: true, collapsed: false, workspacePaths: [] };
    cats.push(defaultCat);
  }

  const pushUncategorized = (p) => {
    const clean = String(p || '').trim();
    if (!clean) return;
    const key = clean.toLowerCase();
    if (seenPaths.has(key)) return;
    seenPaths.add(key);
    defaultCat.workspacePaths.push(clean);
  };

  pushUncategorized(state.heroWorkspace);
  pushUncategorized(state.settings?.defaultWorkspace);
  (state.settings?.recentWorkspaces || []).forEach(pushUncategorized);
  (state.conversations || []).forEach((x) => pushUncategorized(x.conversation?.workspacePath));

  return cats;
}

function getKnownWorkspaces() {
  const list = [];
  const seen = new Set();
  for (const cat of getNormalizedWorkspaceCategories()) {
    for (const ws of cat.workspacePaths) {
      const key = ws.toLowerCase();
      if (!seen.has(key)) {
        seen.add(key);
        list.push(ws);
      }
    }
  }
  return list;
}

function persistWorkspaceCategories(nextCats) {
  state.settings.workspaceCategories = nextCats.map((c) => ({
    id: c.id,
    name: c.name,
    isDefault: !!c.isDefault,
    collapsed: !!c.collapsed,
    workspacePaths: [...c.workspacePaths]
  }));
  wsCatPendingSaves++;
  wsCatSaveQueue = wsCatSaveQueue.catch(() => {}).then(async () => {
    try {
      const updated = await api('/api/settings', { method: 'PUT', body: JSON.stringify(state.settings) });
      if (wsCatPendingSaves === 1 && updated && typeof updated === 'object') {
        state.settings = updated;
      }
    } catch {
      // keep local optimistic categories
    } finally {
      wsCatPendingSaves = Math.max(0, wsCatPendingSaves - 1);
    }
  });
  return wsCatSaveQueue;
}

async function createWorkspaceCategory(rawName) {
  const name = String(rawName || '').trim();
  if (!name) {
    showToast('分类名称不能为空', 'error');
    return false;
  }
  const cats = getNormalizedWorkspaceCategories();
  if (cats.some((c) => c.name.toLowerCase() === name.toLowerCase())) {
    showToast(`分类「${name}」已存在`, 'error');
    return false;
  }
  const id = `cat_${(crypto.randomUUID ? crypto.randomUUID().replace(/-/g, '') : String(Date.now())).slice(0, 8)}`;
  const newCat = { id, name, isDefault: false, collapsed: false, workspacePaths: [] };
  const defIdx = cats.findIndex((c) => c.isDefault);
  if (defIdx >= 0) cats.splice(defIdx, 0, newCat);
  else cats.unshift(newCat);
  creatingWsCategory = false;
  const savePromise = persistWorkspaceCategories(cats);
  renderConversationLists();
  await savePromise;
  showToast(`已创建分类「${name}」`);
  return true;
}

async function renameWorkspaceCategory(catId, rawName) {
  const name = String(rawName || '').trim();
  if (!name) {
    showToast('分类名称不能为空', 'error');
    return false;
  }
  const cats = getNormalizedWorkspaceCategories();
  const target = cats.find((c) => c.id === catId);
  if (!target || target.isDefault) return false;
  if (cats.some((c) => c.id !== catId && c.name.toLowerCase() === name.toLowerCase())) {
    showToast(`分类「${name}」已存在`, 'error');
    return false;
  }
  target.name = name;
  const savePromise = persistWorkspaceCategories(cats);
  renderConversationLists();
  await savePromise;
  showToast(`分类已重命名为「${name}」`);
  return true;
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
  const defCat = cats.find((c) => c.isDefault) || cats[0];
  const existingKeys = new Set(defCat.workspacePaths.map((p) => p.toLowerCase()));
  for (const ws of target.workspacePaths) {
    if (!existingKeys.has(ws.toLowerCase())) {
      existingKeys.add(ws.toLowerCase());
      defCat.workspacePaths.push(ws);
    }
  }
  cats.splice(idx, 1);
  const savePromise = persistWorkspaceCategories(cats);
  renderConversationLists();
  await savePromise;
  showToast(`已删除分类「${target.name}」，工作区已移回「${DEFAULT_WS_CATEGORY_NAME}」`);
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
  if (anchorWsPath) {
    const anchorIdx = targetCat.workspacePaths.findIndex((p) => p.toLowerCase() === anchorWsPath.toLowerCase());
    if (anchorIdx >= 0) {
      targetCat.workspacePaths.splice(placeAfter ? anchorIdx + 1 : anchorIdx, 0, canonical);
    } else {
      targetCat.workspacePaths.push(canonical);
    }
  } else {
    targetCat.workspacePaths.push(canonical);
  }

  const savePromise = persistWorkspaceCategories(cats);
  renderConversationLists();
  await savePromise;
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

  const savePromise = persistWorkspaceCategories(cats);
  renderConversationLists();
  await savePromise;
}

async function toggleWorkspaceCategoryCollapsed(catId) {
  const cats = getNormalizedWorkspaceCategories();
  const target = cats.find((c) => c.id === catId);
  if (!target) return;
  target.collapsed = !target.collapsed;
  const savePromise = persistWorkspaceCategories(cats);
  renderConversationLists();
  await savePromise;
}

function isCurrentRoomWorkspaceLocked() {
  if (state.draftRoom) return false;
  const d = state.detail;
  if (!d?.conversation) return false;
  return (Array.isArray(d.messages) && d.messages.length > 0) || !!d.conversation.worktreePath || state.isRunning;
}

function recordWorkspaceLocallyAndSave(path) {
  const clean = String(path || '').trim();
  if (!clean) return Promise.resolve();
  const prev = Array.isArray(state.settings.recentWorkspaces) ? state.settings.recentWorkspaces : [];
  const next = [clean, ...prev.filter((x) => String(x || '').trim().toLowerCase() !== clean.toLowerCase())].slice(0, 20);
  state.settings.recentWorkspaces = next;
  return api('/api/settings', { method: 'PUT', body: JSON.stringify(state.settings) }).then((s) => {
    state.settings = s;
  }).catch(() => {});
}

async function addWorkspaceToSidebar(path) {
  const clean = String(path || '').trim();
  if (!clean) return;
  collapsedWorkspaces.delete(clean.toLowerCase());
  saveCollapsedWorkspaces();
  const cats = getNormalizedWorkspaceCategories();
  const existsInCat = cats.some((c) => c.workspacePaths.some((p) => p.toLowerCase() === clean.toLowerCase()));
  if (!existsInCat) {
    const defCat = cats.find((c) => c.isDefault) || cats[0];
    defCat.collapsed = false;
    defCat.workspacePaths.push(clean);
    state.settings.workspaceCategories = cats;
  }
  if (!state.settings.defaultWorkspace) state.settings.defaultWorkspace = clean;
  if (!state.heroWorkspace) state.heroWorkspace = clean;
  await recordWorkspaceLocallyAndSave(clean);
  renderConversationLists();
  showToast(`已添加工作区「${basename(clean)}」`);
}

async function removeWorkspaceFromSidebar(path) {
  const clean = String(path || '').trim();
  if (!clean) return;
  const key = clean.toLowerCase();
  const children = (state.conversations || []).filter((x) => (x.conversation?.workspacePath || '').trim().toLowerCase() === key);
  if (children.length > 0) {
    showToast(`该工作区下仍有 ${children.length} 个会话，请先删除会话后再移除工作区`, 'error');
    return;
  }
  const prev = Array.isArray(state.settings.recentWorkspaces) ? state.settings.recentWorkspaces : [];
  state.settings.recentWorkspaces = prev.filter((x) => String(x || '').trim().toLowerCase() !== key);
  state.settings.workspaceCategories = getNormalizedWorkspaceCategories().map((c) => ({
    ...c,
    workspacePaths: c.workspacePaths.filter((p) => p.toLowerCase() !== key)
  }));
  const remaining = getKnownWorkspaces().filter((x) => x.toLowerCase() !== key);
  const fallback = remaining[0] || '';
  if ((state.settings.defaultWorkspace || '').trim().toLowerCase() === key) state.settings.defaultWorkspace = fallback;
  if ((state.heroWorkspace || '').trim().toLowerCase() === key) state.heroWorkspace = fallback;
  if (state.draftRoom && (state.draftRoom.workspacePath || '').trim().toLowerCase() === key) {
    state.draftRoom.workspacePath = fallback;
  }
  collapsedWorkspaces.delete(key);
  saveCollapsedWorkspaces();
  try {
    state.settings = await api('/api/settings', { method: 'PUT', body: JSON.stringify(state.settings) });
  } catch {}
  renderConversationLists();
  if (!$('heroView').hidden) renderHeroState();
  else if (state.draftRoom) renderDraftRoom();
  else updateWorkspaceBreadcrumb();
  showToast(`已移除工作区「${basename(clean)}」`);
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
  collapsedWorkspaces.delete(clean.toLowerCase());
  saveCollapsedWorkspaces();
  if (scope === 'draft' && state.draftRoom) {
    state.draftRoom.workspacePath = clean;
    await recordWorkspaceLocallyAndSave(clean);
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
    state.settings = await api('/api/settings');
    await loadConversations();
    renderActiveConversation();
    const shell = $('appShell');
    if (!shell.classList.contains('drawer-collapsed') && getActiveWorkbenchKind() === 'git') {
      loadGitDiff();
    }
    showToast(`当前会话工作目录已改为 ${basename(clean)}`);
    return;
  }
  state.heroWorkspace = clean;
  state.settings.defaultWorkspace = clean;
  await recordWorkspaceLocallyAndSave(clean);
  renderConversationLists();
  if (!$('heroView').hidden) renderHeroState();
  else updateWorkspaceBreadcrumb();
  showToast(`默认工作目录已设为 ${basename(clean)}`);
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
  updateHeroOrchestratorLabel();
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

function getModelEffortKey(agentId, modelId) {
  const aid = String(agentId || '').trim().toLowerCase();
  const base = (parseProviderModelRoute(modelId) ? modelId : splitModelEffortSuffix(modelId).base).trim().toLowerCase();
  return aid && base ? `${aid}::${base}` : '';
}

function getRememberedModelEffort(agent, modelId) {
  if (!agent) return '';
  const effModel = String(modelId || agent.defaultModel || agent.cliDefaultModel || '').trim();
  const map = state.settings?.modelDefaultEfforts || {};
  const exactKey = effModel ? `${String(agent.id || '').toLowerCase()}::${effModel.toLowerCase()}` : '';
  const baseKey = getModelEffortKey(agent.id, effModel);
  const directHit = (exactKey && map[exactKey]) || (baseKey && map[baseKey]);
  if (directHit) {
    const norm = normalizeEffortId(directHit);
    if (norm !== 'auto') return norm;
  }
  if (parseProviderModelRoute(effModel)) return '';
  const { tag } = splitModelEffortSuffix(effModel);
  return tag || '';
}

async function rememberModelDefaultEffort(agent, modelId, effortId) {
  if (!agent || !modelId) return;
  const baseKey = getModelEffortKey(agent.id, modelId);
  if (!baseKey) return;
  const norm = normalizeEffortId(effortId);
  state.settings.modelDefaultEfforts = { ...(state.settings.modelDefaultEfforts || {}) };
  if (norm === 'auto') {
    delete state.settings.modelDefaultEfforts[baseKey];
  } else {
    state.settings.modelDefaultEfforts[baseKey] = norm;
  }
  try {
    state.settings = await api('/api/settings', { method: 'PUT', body: JSON.stringify(state.settings) });
  } catch {}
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
  document.querySelectorAll('[data-open-effort]').forEach((btn) => {
    btn.classList.toggle('active', cur !== 'auto');
    btn.textContent = `🧠 思考·${meta.shortLabel}`;
  });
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
        (requested !== 'auto' ? `<button type="button" class="effort-pop-reset" data-effort-pick="auto">恢复自动</button>` : '') +
        `<span id="effortPopCurBadge" class="effort-pop-cur">${escapeHtml(meta.label)} (${escapeHtml(meta.badge)})</span>` +
      `</span>` +
    `</div>` +
    `<div id="effortCylinderStage" class="effort-cylinder-stage" role="slider" tabindex="0" aria-label="全局思考强度能量柱" aria-valuemin="0" aria-valuemax="${REASONING_LEVEL_META.length - 1}" aria-valuenow="${idx}">` +
      `<canvas id="effortCylinderCanvas" class="effort-cylinder-canvas"></canvas>` +
    `</div>` +
    `<div class="effort-ticks">${REASONING_LEVEL_META.map((m) => `<button type="button" class="effort-tick-btn${m.id === requested ? ' selected' : ''}" data-effort-pick="${m.id}">${escapeHtml(m.label)}</button>`).join('')}</div>` +
    `<div class="effort-map-box">` +
      `<div class="effort-map-label">${requested === 'auto' ? '当前会话各角色默认档位（来自模型级联选择）：' : '当前会话各角色全局覆写生效档位：'}</div>` +
      buildEffortMappingRowsHtml(requested) +
    `</div>`;
}

async function saveReasoningEffort(levelId) {
  const norm = normalizeEffortId(levelId);
  state.settings.reasoningEffort = norm;
  updateEffortPills();
  const pop = $('effortPopover');
  if (pop && !pop.hidden) {
    const meta = REASONING_LEVEL_META.find((m) => m.id === norm) || REASONING_LEVEL_META[0];
    const badgeEl = $('effortPopCurBadge');
    if (badgeEl) badgeEl.textContent = `${meta.label} (${meta.badge})`;
    pop.querySelectorAll('.effort-tick-btn').forEach((b) => b.classList.toggle('selected', b.dataset.effortPick === norm));
    const mapBox = pop.querySelector('.effort-map-box');
    if (mapBox) {
      mapBox.innerHTML =
        `<div class="effort-map-label">${norm === 'auto' ? '当前会话各角色默认档位（来自模型级联选择）：' : '当前会话各角色全局覆写生效档位：'}</div>` +
        buildEffortMappingRowsHtml(norm);
    }
  }
  try {
    state.settings = await api('/api/settings', { method: 'PUT', body: JSON.stringify(state.settings) });
    updateEffortPills();
  } catch {}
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

    const badgeEl = $('effortPopCurBadge');
    if (badgeEl) badgeEl.textContent = `${meta.label} (${meta.badge})`;
    pop.querySelectorAll('.effort-tick-btn').forEach((b) => b.classList.toggle('selected', b.dataset.effortPick === norm));
    const mapBox = pop.querySelector('.effort-map-box');
    if (mapBox) {
      mapBox.innerHTML =
        `<div class="effort-map-label">${norm === 'auto' ? '当前会话各角色默认档位（来自模型级联选择）：' : '当前会话各角色全局覆写生效档位：'}</div>` +
        buildEffortMappingRowsHtml(norm);
    }
  };

  const ratioToId = (r) => {
    const idx = Math.max(0, Math.min(REASONING_LEVEL_META.length - 1, Math.round(r * (REASONING_LEVEL_META.length - 1))));
    return REASONING_LEVEL_META[idx].id;
  };

  const applyPointer = (clientX, burst = false) => {
    const rect = stage.getBoundingClientRect();
    const pad = 16;
    const trackW = Math.max(80, rect.width - pad * 2);
    const r = Math.max(0, Math.min(1, (clientX - rect.left - pad) / trackW));
    hoverRatio = r;
    previewLevel(ratioToId(r), burst);
    if (isDragging) targetRatio = Math.max(0.05, r);
  };

  stage.onpointerdown = (e) => {
    isDragging = true;
    stage.setPointerCapture(e.pointerId);
    applyPointer(e.clientX, true);
  };
  stage.onpointermove = (e) => {
    const rect = stage.getBoundingClientRect();
    const pad = 16;
    const trackW = Math.max(80, rect.width - pad * 2);
    hoverRatio = Math.max(0, Math.min(1, (e.clientX - rect.left - pad) / trackW));
    if (isDragging) applyPointer(e.clientX, false);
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
  stage.onwheel = (e) => {
    e.preventDefault();
    const delta = e.deltaY < 0 || e.deltaX > 0 ? 1 : -1;
    const nextIdx = Math.max(0, Math.min(REASONING_LEVEL_META.length - 1, activeIdx + delta));
    const nextId = REASONING_LEVEL_META[nextIdx].id;
    previewLevel(nextId, true);
    saveReasoningEffort(nextId);
  };
  stage.onkeydown = (e) => {
    if (e.key === 'ArrowRight' || e.key === 'ArrowUp') {
      e.preventDefault();
      const nextIdx = Math.min(REASONING_LEVEL_META.length - 1, activeIdx + 1);
      previewLevel(REASONING_LEVEL_META[nextIdx].id, true);
      saveReasoningEffort(REASONING_LEVEL_META[nextIdx].id);
    } else if (e.key === 'ArrowLeft' || e.key === 'ArrowDown') {
      e.preventDefault();
      const nextIdx = Math.max(0, activeIdx - 1);
      previewLevel(REASONING_LEVEL_META[nextIdx].id, true);
      saveReasoningEffort(REASONING_LEVEL_META[nextIdx].id);
    }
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
  pop.hidden = false;

  const rect = anchorBtn.getBoundingClientRect();
  const popRect = pop.getBoundingClientRect();
  const left = Math.min(window.innerWidth - popRect.width - 12, Math.max(12, rect.right - popRect.width));
  const top = Math.max(12, rect.top - popRect.height - 10);
  pop.style.left = `${left}px`;
  pop.style.top = `${top}px`;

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

  const policyLabel = (p) => (p === 'safe' ? '安全审批' : '完全访问');
  const scopeTitles = { room: '当前对话', project: '当前项目', global: '全局设置' };
  const inheritedFromProject = permState.projectPermission || permState.globalPermission || 'auto';
  const currentValue = activeScope === 'room'
    ? permState.roomPermission
    : (activeScope === 'project' ? permState.projectPermission : permState.globalPermission);

  const iconLock = '<svg width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><rect x="3" y="11" width="18" height="11" rx="2"/><path d="M7 11V7a5 5 0 0 1 10 0v4"/></svg>';
  const iconAuto = '<svg width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M12 22s8-4 8-10V5l-8-3-8 3v7c0 6 8 10 8 10z"/><path d="M12 8v4"/><path d="M12 16h.01"/></svg>';
  const iconFollow = '<svg width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><polyline points="9 14 4 9 9 4"/><path d="M20 20v-7a4 4 0 0 0-4-4H4"/></svg>';

  const options = [];
  if (activeScope === 'room') {
    options.push({
      value: '',
      label: '跟随默认',
      badge: `${permState.projectPermission ? '项目' : '全局'} · ${policyLabel(inheritedFromProject)}`,
      desc: '未单独覆盖时沿用项目或全局权限策略。',
      icon: iconFollow
    });
  } else if (activeScope === 'project') {
    options.push({
      value: '',
      label: '跟随全局',
      badge: `全局 · ${policyLabel(permState.globalPermission)}`,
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
  pop.hidden = false;

  const rect = anchorBtn.getBoundingClientRect();
  const popRect = pop.getBoundingClientRect();
  const left = Math.min(window.innerWidth - popRect.width - 12, Math.max(12, rect.right - popRect.width));
  const top = Math.max(12, rect.top - popRect.height - 10);
  pop.style.left = `${left}px`;
  pop.style.top = `${top}px`;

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
  document.querySelectorAll('[data-toggle-perm]').forEach((btn) => {
    btn.classList.toggle('safe', isSafe);
    btn.title = '点击切换权限策略（安全审批 / 完全访问）';
    btn.textContent = `${scope.name} · ${isSafe ? '安全审批' : '完全访问'}`;
  });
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

function updateHeroOrchestratorLabel() {
  // Mode selector removed from Hero composer (P3)
}

// ---- Agents & Conversations ----

async function loadAgents() {
  state.agents = await api('/api/agents');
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

async function loadConversations() {
  state.conversations = await api('/api/conversations');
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
  document.querySelectorAll('select').forEach(syncCustomSelect);
}

function syncHeroDirectSelectors() {
  const selA = $('heroDirectAgent');
  if (!selA) return;
  const usable = getExecutableAgents();
  const prev = workspace.homeAgent() || selA.value;
  const ordered = [...usable].sort((a, b) => {
    const rank = (x) => (x.authStatus === 'logged_in' || x.authStatus === 'custom_api' ? 0 : 1);
    return rank(a) - rank(b);
  });
  selA.innerHTML = ordered.length
    ? ordered.map((a) => `<option value="${escapeHtml(a.id)}">${escapeHtml(formatAgentOptionLabel(a))}</option>`).join('')
    : '<option value="">无可用智能体</option>';
  if (prev && ordered.some((a) => a.id === prev)) selA.value = prev;
  syncCustomSelect(selA);
  syncHeroDirectModelSelect();
}

function syncHeroDirectModelSelect() {
  const selA = $('heroDirectAgent');
  const selM = $('heroDirectModel');
  if (!selA || !selM) return;
  const agent = state.agents.find((a) => a.id === selA.value) || null;
  const preferred = workspace.project();
  const selected = preferred?.agentId === selA.value ? preferred.model : agent?.defaultModel;
  const { html } = buildAgentModelOptionsHtml(agent, selected || '', false, '默认模型');
  selM.innerHTML = html;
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
    const ordered = [...usable].sort((a, b) => {
      const rank = (x) => (x.authStatus === 'logged_in' || x.authStatus === 'custom_api' ? 0 : 1);
      return rank(a) - rank(b);
    });
    const hasCurrentInUsable = ordered.some((a) => a.id === currentAgentId);
    const currentFallback = (!hasCurrentInUsable && currentAgentId)
      ? state.agents.find((a) => a.id === currentAgentId)
      : null;
    const opts = currentFallback ? [currentFallback, ...ordered] : ordered;
    selA.innerHTML = opts.length
      ? opts.map((a) => {
          const suffix = isModelProvider(a) ? ' (仅作模型提供方，请改选本地 CLI)' : '';
          const dis = currentFallback && a.id === currentFallback.id ? ' disabled' : '';
          return `<option value="${escapeHtml(a.id)}"${dis}>${escapeHtml(formatAgentOptionLabel(a) + suffix)}</option>`;
        }).join('')
      : '<option value="">无可用智能体</option>';
    if (currentAgentId && opts.some((a) => a.id === currentAgentId)) selA.value = currentAgentId;
    syncCustomSelect(selA);
  }
  const ag = state.agents.find((a) => a.id === (selA?.value || currentAgentId)) || null;
  if (selM) {
    selM.innerHTML = buildAgentModelOptionsHtml(ag, member?.modelOverride || '', false, '默认模型').html;
    syncCustomSelect(selM);
  }
  renderAuthWarningStrip($('directAuthWarn'), ag);
}

function syncArenaModelSelects() {
  const pairs = [
    ['arenaAgentA', 'arenaModelA'],
    ['arenaAgentB', 'arenaModelB']
  ];
  for (const [agentSelId, modelSelId] of pairs) {
    const aSel = $(agentSelId);
    const mSel = $(modelSelId);
    if (!aSel || !mSel) continue;
    const agent = state.agents.find((a) => a.id === aSel.value);
    const { html } = buildAgentModelOptionsHtml(agent, agent?.defaultModel || '', false, '跟随智能体默认');
    mSel.innerHTML = html;
    syncCustomSelect(mSel);
  }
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
  const knownWorkspaces = getKnownWorkspaces();
  const activeWsKey = (state.draftRoom?.workspacePath || state.detail?.conversation?.workspacePath || state.heroWorkspace || state.settings.defaultWorkspace || '').trim().toLowerCase();

  const renderItem = (item) => {
    const { conversation: c, members } = item;
    const active = c.id === state.activeId ? 'active' : '';
    const isConvRunning = (c.id === state.activeId) ? !!state.isRunning : !!item.running;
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
    const runningBadge = isConvRunning ? `<span class="conv-running-tag">● 对话中</span>` : inbox.badge(c.id);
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
    const allChildren = (state.conversations || []).filter((x) => (x.conversation?.workspacePath || '').trim().toLowerCase() === key);
    const shownChildren = inbox.filter(wsMatched ? allChildren : allChildren.filter(convMatches));
    if (!shownChildren.length && inboxVal !== 'all') return null;
    if (q && !wsMatched && shownChildren.length === 0) return null;

    const isCollapsed = !q && collapsedWorkspaces.has(key);
    const isCurrentWs = activeWsKey && key === activeWsKey;
    const hasRunning = allChildren.some((x) => (x.conversation.id === state.activeId ? !!state.isRunning : !!x.running));
    const canRemove = allChildren.length === 0;

    return `<div class="ws-folder-group ${isCollapsed ? 'collapsed' : ''} ${isCurrentWs ? 'is-current-ws' : ''}" data-ws-group="${escapeHtml(ws)}" data-ws-cat-id="${escapeHtml(catId)}">` +
      `<div class="ws-folder-head" draggable="true" data-toggle-ws="${escapeHtml(ws)}" title="${escapeHtml(ws)}（按住可拖动排序或跨分类移动）">` +
        `<div class="ws-folder-title-wrap">` +
          `<span class="ws-chevron">▾</span>` +
          `<svg class="ws-folder-ico" width="13" height="13" viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.45"><path d="M2 4.5A1.5 1.5 0 0 1 3.5 3h2.6l1.3 1.5H12.5A1.5 1.5 0 0 1 14 6v5.5a1.5 1.5 0 0 1-1.5 1.5h-9A1.5 1.5 0 0 1 2 11.5v-7z"/></svg>` +
          `<span class="ws-folder-name">${escapeHtml(wsName)}</span>` +
          (hasRunning ? `<span class="ws-running-dot" title="此工作区内有对话正在执行"></span>` : '') +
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
let loadingConversation = false;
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

function persistComposerSession() {
  if (restoringComposerSession) return;
  try {
    const current = composerDraft();
    const input = composerInput();
    if (input) current.text = input.value;
    const savedDrafts = Object.fromEntries([...drafts].map(([key, draft]) => [key, {
      text: typeof draft.text === 'string' ? draft.text : '',
      files: [...(draft.files || [])],
      attachments: [...(draft.attachments || [])]
    }]));
    sessionStorage.setItem(COMPOSER_SESSION_KEY, JSON.stringify({ version: 1, composerKey, drafts: savedDrafts }));
  } catch {}
}

function restoreComposerSession() {
  restoringComposerSession = true;
  try {
    const saved = JSON.parse(sessionStorage.getItem(COMPOSER_SESSION_KEY) || 'null');
    if (!saved || saved.version !== 1 || !saved.drafts || typeof saved.drafts !== 'object') return;
    for (const [key, raw] of Object.entries(saved.drafts)) {
      const draft = normalizeSessionDraft(raw);
      if (draft) drafts.set(key, draft);
    }
    restoredComposerKey = typeof saved.composerKey === 'string' && drafts.has(saved.composerKey)
      ? saved.composerKey
      : null;
    const home = drafts.get('home');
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
  fileSearchSeq++;
  state.mentionHero.open = state.mentionDock.open = false;
  $('heroMentionPopup').hidden = $('mentionPopup').hidden = true;
  const previous = composerDraft();
  previous.text = composerInput().value;
  composerKey = key;
  if (!drafts.has(key)) drafts.set(key, { text: '', files: [], attachments: [] });
  const next = drafts.get(key);
  composerInput().value = next.text;
  state.pendingFiles = next.files;
  state.pendingAttachments = next.attachments;
  renderAttachmentStrips();
}
function leaveSelection(key) {
  thinkingTrace.clear();
  clearTimeout(composerUsageRefreshTimer);
  composerUsageRequestVersion++;
  composerUsageState = { conversationId: '', data: null, pending: false, loaded: false, failed: false };
  composerRunStartedAt = 0;
  inbox.remember();
  pageVersion++;
  selectionVersion++;
  loadingConversation = false;
  switchComposer(key);
  state.eventSource?.close();
  state.eventSource = null;
}
async function selectConversation(id, recordHistory = true, createdDetail = null) {
  const version = ++selectionVersion;
  pageVersion++;
  loadingConversation = true;
  let detail;
  try { detail = createdDetail || await api(`/api/conversations/${id}`); }
  finally { if (version === selectionVersion) loadingConversation = false; }
  if (version !== selectionVersion) return;
  inbox.remember();
  state.eventSource?.close();
  if (state.activeId !== id) {
    thinkingTrace.clear();
    clearTimeout(composerUsageRefreshTimer);
    $('conversationUsageDetails').open = false;
    composerRunStartedAt = 0;
  }
  closeWorkspacePopover();
  closeRosterModelPopover();
  switchComposer(id);
  state.draftRoom = null;
  state.activeId = id;
  renderTerminalSession();
  $('gitFilesList').replaceChildren();
  $('gitMergeBar').hidden = true;
  state.detail = detail;
  state.isRunning = detail.running;
  inbox.view(id);
  workspace.restore(id);
  if (recordHistory) pushHistory(id);
  renderConversationLists();
  renderActiveConversation();
  connectSse(id);
  viewedWrite = viewedWrite.catch(() => {}).then(() => api(`/api/conversations/${id}/viewed`, { method: 'POST' }));
  const shell = $('appShell');
  if (!shell.classList.contains('drawer-collapsed') && getActiveWorkbenchKind() === 'git') {
    loadGitDiff();
  }
}

const roomWrites = new Map();

// Member edits return the full list and room edits return the full conversation.
async function writeRoomPart(part, path, options) {
  const id = state.activeId;
  if (!id) return false;
  const key = id + '/' + part;
  const write = () => api(`/api/conversations/${id}${path}`, options);
  const previous = roomWrites.get(key);
  const request = previous ? previous.catch(() => {}).then(write) : write();
  roomWrites.set(key, request);
  try {
    const result = await request;
    if (roomWrites.get(key) !== request || state.activeId !== id || !state.detail) return false;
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

async function refreshActiveConversation() {
  const id = state.activeId;
  const version = selectionVersion;
  const detail = await api(`/api/conversations/${id}`);
  if (state.activeId !== id || version !== selectionVersion) return;
  state.detail = detail;
  state.isRunning = detail.running;
  renderActiveConversation();
}

function clearActiveConversation() {
  leaveSelection(homeComposerKey());
  closeWorkspacePopover();
  closeRosterModelPopover();
  if (state.eventSource) {
    state.eventSource.close();
    state.eventSource = null;
  }
  state.draftRoom = null;
  state.activeId = null;
  renderTerminalSession();
  state.detail = null;
  state.isRunning = false;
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

function getQuickChatAgents(readyAgents) {
  const configured = Array.isArray(state.settings.quickChatAgentIds) ? state.settings.quickChatAgentIds : [];
  if (configured.length > 0) {
    const selected = readyAgents.filter((a) => configured.includes(a.id));
    if (selected.length > 0) return selected;
  }
  const ordered = [...readyAgents].sort((a, b) => {
    const rank = (x) => (x.authStatus === 'logged_in' || x.authStatus === 'custom_api' ? 0 : 1);
    return rank(a) - rank(b);
  });
  return ordered.slice(0, 3);
}

async function toggleQuickChatAgent(agentId) {
  const readyAgents = getExecutableAgents();
  const currentIds = getQuickChatAgents(readyAgents).map((a) => a.id);
  let nextIds;
  if (currentIds.includes(agentId)) {
    if (currentIds.length <= 1) {
      showToast('快速开聊至少需保留 1 位智能体', 'error');
      return;
    }
    nextIds = currentIds.filter((id) => id !== agentId);
  } else {
    nextIds = [...currentIds, agentId];
  }
  state.settings.quickChatAgentIds = nextIds;
  state.settings = await api('/api/settings', {
    method: 'PUT',
    body: JSON.stringify({ ...state.settings, quickChatAgentIds: nextIds })
  });
  renderHeroState();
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
    if (composerKey === 'home' && drafts.has('home') && !drafts.has(key)) {
      drafts.set(key, drafts.get('home'));
      drafts.delete('home');
      composerKey = key;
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
        const iconsHtml = (t.roles || []).slice(0, 3).map((r) => {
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

function openDirectDraftRoom(preferredAgentId = null, preferredWorkspace = null) {
  const usable = getExecutableAgents();
  if (usable.length === 0) {
    showToast('当前没有已安装并启用的本地智能体，请先在设置中安装或启用 CLI', 'error');
    openSettingsModal('agents');
    return;
  }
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

  closeWorkspacePopover();
  closeRosterModelPopover();
  if (state.eventSource) {
    state.eventSource.close();
    state.eventSource = null;
  }
  state.activeId = null;
  state.detail = null;
  state.isRunning = false;

  if (ws) collapsedWorkspaces.delete(ws.toLowerCase());
  leaveSelection(crypto.randomUUID());
  state.draftRoom = {
    kind: 'direct',
    teamId: null,
    teamName: '',
    customized: false,
    title: `${ag.name} 单聊`,
    titleCustomized: false,
    description: '',
    groupMode: 'mention',
    maxAutoHops: 1,
    workspacePath: ws,
    useWorktree: !!(state.heroUseWorktree ?? state.settings.defaultUseWorktree),
    members: [{
      id: 'draft_0',
      agentId: ag.id,
      displayName: '',
      memberHandle: ag.handle,
      effectiveName: ag.name,
      effectiveHandle: ag.handle,
      rolePrompt: '',
      isModerator: false,
      modelOverride: heroModel,
      reasoningEffortOverride: (!preferredAgentId && $('heroDirectAgent')?.value === ag.id) ? (state.heroDirectEffort || '') : '',
      agentName: ag.name,
      agentHandle: ag.handle,
      agentColor: ag.color || '#6366F1',
      agentDefaultModel: ag.defaultModel || '',
      agentCliDefaultModel: ag.cliDefaultModel || '',
      agentAuthStatus: ag.authStatus || 'unknown'
    }]
  };

  renderConversationLists();
  renderDraftRoom();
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
  const rawList = [];
  const pushOpt = (id, label, providerName = '') => {
    const clean = String(id || '').trim();
    if (!clean) return;
    rawList.push({
      id: clean,
      label: label || clean,
      providerName: providerName || ''
    });
  };
  const defHint = agent?.defaultModel || agent?.cliDefaultModel || '';
  if (currentModelId) {
    const pr = parseProviderModelRoute(currentModelId);
    const prov = pr ? state.agents.find((a) => a.id === pr.providerId) : null;
    pushOpt(currentModelId, modelDisplayName(currentModelId, agent), prov?.name || '');
  }
  if (agent?.defaultModel) {
    const pr = parseProviderModelRoute(agent.defaultModel);
    const prov = pr ? state.agents.find((a) => a.id === pr.providerId) : null;
    pushOpt(agent.defaultModel, modelDisplayName(agent.defaultModel, agent), prov?.name || '');
  }
  if (agent?.cliDefaultModel) pushOpt(agent.cliDefaultModel, modelDisplayName(agent.cliDefaultModel, agent));
  if (Array.isArray(agent?.availableModels)) {
    for (const m of agent.availableModels) {
      if (typeof m === 'string') pushOpt(m, m);
      else if (m && (m.id || m.name)) pushOpt(m.id || m.name, m.label || m.displayName || m.name || m.id);
    }
  }
  if (agent && !isModelProvider(agent)) {
    for (const p of getCompatibleProvidersForAgent(agent)) {
      for (const m of getProviderModelIds(p)) {
        const route = encodeProviderModelRoute(p.id, m.id);
        pushOpt(route, `${m.label || m.id} · ${p.name}`, p.name);
      }
    }
  }

  const groups = [];
  const byBase = new Map();
  const isAgy = isAntigravityAgent(agent);

  for (const item of rawList) {
    const isBorrowed = !!parseProviderModelRoute(item.id);
    const { base, tag } = (isAgy && !isBorrowed) ? splitModelEffortSuffix(item.id) : { base: item.id, tag: null };
    const key = base.toLowerCase();
    let grp = byBase.get(key);
    if (!grp) {
      const cap = getAgentSupportedEfforts(agent, item.id);
      const baseEfforts = cap.mode === 'none' ? [] : cap.levels;
      grp = {
        key,
        id: base,
        label: tag ? base : (item.label || base),
        providerName: item.providerName || '',
        isBorrowed,
        efforts: tag ? [] : REASONING_ORDER.filter((x) => baseEfforts.includes(x)),
        variants: {},
        defaultTargetId: item.id,
        defaultVariantTag: tag || ''
      };
      byBase.set(key, grp);
      groups.push(grp);
    }
    if (tag) {
      grp.variants[tag] = item.id;
      if (!grp.efforts.includes(tag)) {
        grp.efforts = REASONING_ORDER.filter((x) => x === tag || grp.efforts.includes(x));
      }
    }
  }

  return { defHint, groups };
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
  const currentModel = isHero
    ? (selectEl.value || '')
    : (member?.modelOverride || selectEl.value || '');
  const currentEffort = isHero
    ? (state.heroDirectEffort || '')
    : (member?.reasoningEffortOverride || '');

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
  const effHandle = member.effectiveHandle || member.memberHandle || member.agentHandle || '';
  const effName = member.effectiveName || member.displayName || member.agentName || '';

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
  const groupKeyOf = (mid) => {
    const clean = String(mid || '').trim();
    if (!clean) return '';
    if (parseProviderModelRoute(clean)) return clean.toLowerCase();
    const isAgy = isAntigravityAgent(agent);
    return (isAgy ? splitModelEffortSuffix(clean).base : clean).toLowerCase();
  };
  const activeBase = groupKeyOf(currentModel || defHint);
  const hoveredKeyInit = (currentModel && groups.find((g) => g.key === activeBase)?.key)
    || groups[0]?.key
    || '';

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

  const resolvedEffForGroup = (grp) => {
    const remembered = getRememberedModelEffort(agent, grp.variants[grp.defaultVariantTag] || grp.id);
    if (grp.key === activeBase && currentEffort) return currentEffort;
    if (grp.key === activeBase && currentModel && !parseProviderModelRoute(currentModel) && splitModelEffortSuffix(currentModel).tag) {
      return splitModelEffortSuffix(currentModel).tag;
    }
    return remembered || grp.defaultVariantTag || '';
  };

  const renderSubmenuHtml = (st) => {
    if (st.hoveredKey === '__default__') {
      const defEfforts = getAgentSupportedEfforts(agent, defHint).levels;
      if (!defEfforts.length) {
        return `<div class="model-effort-subhead">跟随默认模型</div>` +
          `<div class="model-effort-sublist"><button type="button" class="model-effort-opt selected" data-pick-model="" data-pick-effort=""><span>自动跟随默认</span><span class="model-opt-check">✓</span></button></div>` +
          `<div class="model-effort-subfoot">跟随 Agent 全局配置模型</div>`;
      }
      const curDefEff = (!st.currentModel ? (st.currentEffort || getRememberedModelEffort(agent, defHint)) : getRememberedModelEffort(agent, defHint)) || '';
      return `<div class="model-effort-subhead">默认模型 · ${escapeHtml(shortModelLabel(defHint || '默认'))}</div>` +
        `<div class="model-effort-sublist">` +
          `<button type="button" class="model-effort-opt ${!curDefEff ? 'selected' : ''}" data-pick-model="" data-pick-effort=""><span>跟随 CLI 默认</span>${!curDefEff ? '<span class="model-opt-check">✓</span>' : ''}</button>` +
          defEfforts.map((lv) => {
            const isSel = !st.currentModel && curDefEff === lv;
            return `<button type="button" class="model-effort-opt ${isSel ? 'selected' : ''}" data-pick-model="" data-pick-effort="${escapeHtml(lv)}">` +
              `<span>${escapeHtml(EFFORT_ZH_NAMES[lv] || lv)}</span>` +
              (isSel ? '<span class="model-opt-check">✓</span>' : '') +
            `</button>`;
          }).join('') +
        `</div>` +
        `<div class="model-effort-subfoot">选定即设为默认思考强度（全局柱体为「自动」时生效）</div>`;
    }

    const grp = st.groups.find((g) => g.key === st.hoveredKey);
    if (!grp) {
      return `<div class="model-effort-subhead">思考强度</div><div class="model-effort-subfoot">悬停左侧模型查看可用思考档位</div>`;
    }
    if (!grp.efforts.length) {
      const targetModelId = grp.defaultTargetId;
      const isSel = st.currentModel.toLowerCase() === targetModelId.toLowerCase();
      return `<div class="model-effort-subhead">${escapeHtml(grp.label)}</div>` +
        `<div class="model-effort-sublist">` +
          `<button type="button" class="model-effort-opt ${isSel ? 'selected' : ''}" data-pick-model="${escapeHtml(targetModelId)}" data-pick-effort="">` +
            `<span>直接选用（无思考档位）</span>${isSel ? '<span class="model-opt-check">✓</span>' : ''}` +
          `</button>` +
        `</div>` +
        `<div class="model-effort-subfoot">该模型未声明可调思考档位</div>`;
    }

    const curTag = resolvedEffForGroup(grp);
    return `<div class="model-effort-subhead">${escapeHtml(grp.label)}</div>` +
      `<div class="model-effort-sublist">` +
        grp.efforts.map((lv) => {
          const targetId = grp.variants[lv] || grp.defaultTargetId;
          const isModelMatch = st.currentModel
            ? groupKeyOf(st.currentModel) === grp.key
            : (st.defHint && groupKeyOf(st.defHint) === grp.key);
          const isSel = isModelMatch && curTag === lv;
          return `<button type="button" class="model-effort-opt ${isSel ? 'selected' : ''}" data-pick-model="${escapeHtml(targetId)}" data-pick-effort="${escapeHtml(lv)}">` +
            `<span>${escapeHtml(EFFORT_ZH_NAMES[lv] || lv)}</span>` +
            (isSel ? '<span class="model-opt-check">✓</span>' : '') +
          `</button>`;
        }).join('') +
      `</div>` +
      `<div class="model-effort-subfoot">已选为该角色默认；全局「自动」时直接按此运行</div>`;
  };

  const renderCascadeBody = () => {
    const st = activeRosterPopState;
    if (!st) return;
    const isDefaultSel = !st.currentModel;
    const defMetaEff = (!st.currentModel ? st.currentEffort : '') || getRememberedModelEffort(agent, defHint);
    const defMeta = defMetaEff ? ` · 默认 ${shortEffortLabel(defMetaEff)}` : '';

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
          `<button class="model-opt-btn ${isDefaultSel ? 'selected' : ''} ${st.hoveredKey === '__default__' ? 'hovered' : ''}" data-cascade-model="__default__" type="button">` +
            `<div class="model-opt-main">` +
              `<div class="model-opt-name-row"><span class="model-opt-name">${escapeHtml(defHint ? `跟随默认 (${shortModelLabel(defHint)})` : '跟随智能体默认')}</span></div>` +
              (defMeta ? `<div class="model-opt-meta">${escapeHtml(defMeta.replace(/^ · /, ''))}</div>` : '') +
            `</div>` +
            `<span class="model-opt-right">${isDefaultSel ? '<span class="model-opt-check">✓</span>' : ''}<span class="model-opt-chev">›</span></span>` +
          `</button>` +
          st.groups.map((grp) => {
            const isSel = !!st.currentModel && groupKeyOf(st.currentModel) === grp.key;
            const isHov = st.hoveredKey === grp.key;
            const effBadge = resolvedEffForGroup(grp);
            const effText = grp.efforts.length
              ? `默认 ${shortEffortLabel(effBadge) || 'CLI 默认'}`
              : '默认运行';
            const metaText = grp.providerName
              ? `来自 ${grp.providerName}` + (grp.efforts.length ? ` · ${effText}` : '')
              : effText;
            return `<button class="model-opt-btn ${isSel ? 'selected' : ''} ${isHov ? 'hovered' : ''}" data-cascade-model="${escapeHtml(grp.key)}" type="button">` +
              `<div class="model-opt-main">` +
                `<div class="model-opt-name-row"><span class="model-opt-name">${escapeHtml(grp.label)}</span></div>` +
                `<div class="model-opt-meta">${escapeHtml(metaText)}</div>` +
              `</div>` +
              `<span class="model-opt-right">${isSel ? '<span class="model-opt-check">✓</span>' : ''}${grp.efforts.length ? '<span class="model-opt-chev">›</span>' : ''}</span>` +
            `</button>`;
          }).join('') +
        `</div>` +
        `<div id="modelEffortSubPane" class="model-effort-sub">${renderSubmenuHtml(st)}</div>` +
      `</div>`;
  };

  activeRosterPopState.refreshSub = () => {
    const sub = $('modelEffortSubPane');
    if (sub && activeRosterPopState) sub.innerHTML = renderSubmenuHtml(activeRosterPopState);
    if (activeRosterPopState) {
      pop.querySelectorAll('[data-cascade-model]').forEach((b) => {
        b.classList.toggle('hovered', b.dataset.cascadeModel === activeRosterPopState.hoveredKey);
      });
    }
  };

  renderCascadeBody();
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

function renderGroupRoomChrome({ title, groupMode, maxAutoHops, requireStageApproval, workspacePath, useWorktree, branchName, members, isDraft }) {
  const isLocked = isDraft ? false : isCurrentRoomWorkspaceLocked();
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
    const gateOn = !!(requireStageApproval ?? (isDraft ? state.draftRoom?.requireStageApproval : state.detail?.conversation?.requireStageApproval));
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
    const effHandle = m.effectiveHandle || m.memberHandle || m.agentHandle;
    const effName = m.effectiveName || m.displayName || m.agentName;
    const effModel = m.modelOverride || m.agentDefaultModel || m.agentCliDefaultModel || '';
    const mAgent = state.agents.find((x) => x.id === m.agentId);
    const effTag = m.reasoningEffortOverride || getRememberedModelEffort(mAgent, effModel);
    const mShort = effModel
      ? ` · ${shortModelLabel(effModel)}${effTag ? `·${shortEffortLabel(effTag)}` : ''}`
      : (effTag ? ` · ${shortEffortLabel(effTag)}` : '');
    const avatarHtml = renderCliAvatarHtml({
      agentId: m.agentId,
      handle: effHandle,
      name: m.agentName || effName,
      color: m.agentColor,
      size: 18,
      circle: true,
      active: false
    });
    return `<button class="group-roster-pill" data-roster-idx="${idx}" data-roster-member-id="${escapeHtml(m.id || '')}" data-roster-is-draft="${isDraft ? '1' : '0'}" data-roster-agent-id="${escapeHtml(m.agentId)}" data-roster-name="${escapeHtml(effName)}" title="${escapeHtml(`点击快捷切换 ${effName} (@${effHandle}) 的模型${effModel ? ` [当前: ${effModel}]` : ''}`)}" type="button">` +
      avatarHtml +
      `<span>@${escapeHtml(effHandle)}${m.isModerator ? '★' : ''}</span><span style="opacity:0.68">${escapeHtml(mShort)}</span><span class="roster-model-caret">▾</span>` +
      `</button>`;
  }).join('');
}

function buildGroupWelcomeCardHtml(title, description, groupMode, maxAutoHops, workspacePath, useWorktree, members, isDraft) {
  const rolesHtml = members.map((m) => {
    const effHandle = m.effectiveHandle || m.memberHandle || m.agentHandle;
    const effName = m.effectiveName || m.displayName || m.agentName;
    const effModel = m.modelOverride || m.agentDefaultModel || m.agentCliDefaultModel || '默认模型';
    const roleAvHtml = renderCliAvatarHtml({
      agentId: m.agentId,
      handle: effHandle,
      name: m.agentName || effName,
      color: m.agentColor,
      size: 20,
      circle: true,
      active: false
    });
    return `<button class="group-welcome-role" data-welcome-mention="@${escapeHtml(effHandle)} " type="button">` +
      `<div style="display:flex;justify-content:space-between;align-items:center;gap:6px;">` +
        `<span style="display:inline-flex;align-items:center;gap:7px;font-weight:600;font-size:12.8px;">${roleAvHtml}<span>${escapeHtml(effName)}</span></span>` +
        `<span style="font-size:11px;color:#a5b4fc;font-family:var(--font-mono);">@${escapeHtml(effHandle)}${m.isModerator ? ' ★' : ''}</span>` +
      `</div>` +
      `<div style="font-size:11px;color:var(--text-muted);margin-top:3px;">${escapeHtml(m.agentName)} · ${escapeHtml(shortModelLabel(effModel))}</div>` +
    `</button>`;
  }).join('');

  return `<div class="group-welcome-card">` +
    `<div class="group-welcome-head">` +
      `<div>` +
        `<div class="group-welcome-title">👥 ${escapeHtml(title)}${isDraft ? ' <span class="group-draft-badge">未建房草稿</span>' : ''}</div>` +
        `<div class="group-welcome-sub">${escapeHtml(description || `${MODE_LABELS[groupMode] || groupMode} · ${describeHopLimit(maxAutoHops)}`)}</div>` +
      `</div>` +
    `</div>` +
    `<div class="group-welcome-roles">${rolesHtml}</div>` +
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
    renderGroupRoomChrome({
      title: draft.title,
      groupMode: draft.groupMode,
      maxAutoHops: draft.maxAutoHops,
      requireStageApproval: !!draft.requireStageApproval,
      workspacePath: draft.workspacePath,
      useWorktree: draft.useWorktree,
      branchName: '',
      members: draft.members,
      isDraft: true
    });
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

function renderActiveConversation() {
  const d = state.detail;
  if (!d) {
    if (state.draftRoom) renderDraftRoom();
    else renderHeroState();
    return;
  }
  const c = d.conversation;
  const isGroup = c.kind === 'group';

  $('convTitle').textContent = c.title;
  $('convTitle').classList.add('editable');
  $('convBranchPill').hidden = !c.branchName;
  $('convBranchPill').textContent = c.branchName || '';

  if (isGroup) {
    setHopLimitSelectValue($('maxHopsSelect'), c.maxAutoHops);
    renderGroupRoomChrome({
      title: c.title,
      groupMode: c.groupMode,
      maxAutoHops: c.maxAutoHops,
      requireStageApproval: !!c.requireStageApproval,
      workspacePath: c.workspacePath,
      useWorktree: !!c.worktreePath,
      branchName: c.branchName,
      members: d.members,
      isDraft: false
    });
  } else {
    syncDirectChatSelectors(d.members[0]);
  }

  updateWorkspaceBreadcrumb();
  renderMembersPane();
  renderTasksPane();
  renderApprovalsBanner();
  updateRunningUi();

  $('heroView').hidden = true;
  $('timelineWrap').hidden = false;
  updateContextControls(isGroup ? 'group' : 'direct');
  renderMentionChips();
  renderAttachmentStrips();
  renderQueuedMessages();
  dispatchHub?.sync({ isGroup, isRunning: state.isRunning, detail: d });

  if (isGroup && d.messages.length === 0) {
    $('timeline').innerHTML = buildGroupWelcomeCardHtml(
      c.title,
      '',
      c.groupMode,
      c.maxAutoHops,
      c.workspacePath,
      !!c.worktreePath,
      d.members,
      false
    );
  } else if (!isGroup && d.messages.length === 0) {
    const m = d.members[0];
    $('timeline').innerHTML =
      `<div class="group-welcome-card">` +
        `<div class="group-welcome-title">💬 ${escapeHtml(c.title)}</div>` +
        `<div class="group-welcome-sub" style="margin-top:4px;">智能体：${escapeHtml(m?.agentName || '')} (@${escapeHtml(m?.agentHandle || '')})</div>` +
        `<div style="display:flex;align-items:center;gap:6px;flex-wrap:wrap;margin-top:8px;">` +
          `<button class="ws-pill-btn" data-open-ws-picker="active" type="button" title="点击切换当前会话工作区">📁 ${escapeHtml(basename(c.workspacePath))} <span class="pill-caret">▾</span></button>` +
        `</div>` +
      `</div>`;
  } else {
    renderTimeline();
  }

  $('composerInput').placeholder = isGroup
    ? '在群聊中发言… @ 点名角色或引用文件，/ 输入命令，Ctrl+V 粘贴截图，支持拖拽文件'
    : '输入消息… @ 引用文件，/ 输入命令，Ctrl+V 粘贴截图，支持拖拽文件';
}

function renderMentionChipsFromList(members, isGroup) {
  if (!isGroup || !Array.isArray(members) || members.length === 0) {
    $('mentionChips').innerHTML = '';
    return;
  }
  const chips = members.map((m) => {
    const effHandle = m.effectiveHandle || m.memberHandle || m.agentHandle;
    const effName = m.effectiveName || m.displayName || m.agentName;
    const eff = m.modelOverride || m.agentDefaultModel || m.agentCliDefaultModel || '';
    const mTag = eff ? `<span class="chip-model-tag">· ${escapeHtml(shortModelLabel(eff))}</span>` : '';
    const warn = m.agentAuthStatus === 'logged_out'
      ? `<span class="chip-auth-warn" data-open-auth-settings="1" title="该 CLI 未登录，点击前往设置登录">⚠未登录</span>`
      : '';
    const titleLabel = m.displayName ? `${m.displayName} (${m.agentName})` : m.agentName;
    const chipAv = renderCliAvatarHtml({
      agentId: m.agentId,
      handle: effHandle,
      name: m.agentName || effName,
      color: m.agentColor,
      size: 16,
      circle: true,
      active: false
    });
    return `<button class="chip-btn" data-insert-mention="@${escapeHtml(effHandle)} " title="${escapeHtml(titleLabel)}" type="button">` +
      chipAv +
      `@${escapeHtml(effHandle)}${m.displayName ? ` ${escapeHtml(effName)}` : ''}${m.isModerator ? ' ★' : ''}${mTag}${warn}` +
      `</button>`;
  });
  chips.push(`<button class="chip-btn" data-insert-mention="@all " type="button">@all 全员</button>`);
  $('mentionChips').innerHTML = chips.join('');
}

function renderMentionChips() {
  const d = state.detail;
  if (!d) {
    if (state.draftRoom) {
      renderMentionChipsFromList(state.draftRoom.members, state.draftRoom.kind === 'group');
    } else {
      $('mentionChips').innerHTML = '';
    }
    return;
  }
  renderMentionChipsFromList(d.members, d.conversation.kind === 'group');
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

function renderTimeline() {
  const d = state.detail;
  if (!d) return;
  const tl = $('timeline');
  const older = d.hasOlder ? '<button type="button" class="btn btn-ghost" data-history="before">查看更早消息</button>' : '';
  const newer = d.hasNewer ? '<button type="button" class="btn btn-ghost" data-history="after">查看后续消息</button>' : '';
  tl.innerHTML = older + d.messages.map(renderMessageCard).join('') + newer;
  thinkingTrace.restoreTimeline(tl);
  tl.scrollTop = tl.scrollHeight;
  updateScrollBottomButton();
}

let pageVersion = 0;
async function loadMessagePage(direction, cursor) {
  const id = state.activeId;
  const version = ++pageVersion;
  const tl = $('timeline');
  const page = await api(`/api/conversations/${id}/messages?${direction}=${cursor}`);
  if (state.activeId !== id || version !== pageVersion || !page.messages.length) return;
  Object.assign(state.detail, page);
  renderTimeline();
  tl.scrollTop = 0;
}

function findCheckpointForMessage(msgId) {
  return state.detail?.checkpoints?.find((cp) => cp.messageId === msgId) || null;
}

function formatDuration(ms) {
  if (!ms || ms <= 0) return '';
  return ms >= 1000 ? `${(ms / 1000).toFixed(1)}s` : `${ms}ms`;
}

function formatMsgTime(iso) {
  if (!iso) return '';
  const dt = new Date(iso);
  if (Number.isNaN(dt.getTime())) return '';
  return dt.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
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

function renderMessageCard(m) {
  let cls = 'msg-card';
  if (m.senderType === 'user') cls += ' user-msg';
  else if (m.senderType === 'system') cls += ' system-msg';
  else if (m.senderType === 'agent') cls += ' agent-msg';

  const members = state.detail?.members || [];
  const matchedMember = m.senderType === 'agent'
    ? members.find(mem => m.senderMemberId && mem.id === m.senderMemberId) || members.find((mem) => {
        const expected = mem.displayName ? `${mem.displayName} (${mem.agentName})` : mem.agentName;
        return expected === m.senderName;
      }) || members.find((mem) => mem.agentId === m.senderAgentId)
    : null;

  const initial = escapeHtml((m.senderName || 'A').slice(0, 2).toUpperCase());
  const hopHtml = m.hopDepth > 0 ? `<span class="hop-badge">自动接力 · 第 ${m.hopDepth} 轮</span>` : '';
  const isGroup = state.detail?.conversation?.kind === 'group';
  const modHtml = isGroup && matchedMember?.isModerator ? `<span class="hop-badge" style="color:#fcd34d;">★ 主持</span>` : '';
  const modelHtml = m.senderType === 'agent' && m.modelUsed
    ? `<span class="msg-model-pill" title="${escapeHtml(modelDisplayName(m.modelUsed))}">${escapeHtml(shortModelLabel(m.modelUsed))}</span>`
    : '';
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

  const cp = findCheckpointForMessage(m.id);
  const canRetry = m.senderType === 'agent' && (m.status === 'error' || m.status === 'cancelled') &&
    !state.detail?.hasNewer && !state.detail?.messages?.some(next => next.id > m.id && (
      next.senderType === 'user' ||
      (next.senderType === 'system' && ['新会话上下文', '上下文压缩 (/compact)'].includes(next.senderName)) ||
      (next.senderType === 'agent' && (state.detail.conversation.kind === 'direct' ||
        (m.senderMemberId && next.senderMemberId === m.senderMemberId)))));
  const canEditResend = m.senderType === 'user';
  const actionsHtml = `<span class="msg-action-bar">` +
    (canRetry ? `<button class="msg-mini-btn" data-retry-alternate="${m.id}" type="button">换模型</button>` : '') +
    (m.senderType === 'agent' && m.status !== 'streaming' ? `<button class="msg-mini-btn" data-message-usage="${m.id}" type="button">用量</button>` : '') +
    (m.status !== 'streaming' ? `<button class="msg-mini-btn" data-pin-context="${m.id}" type="button">${state.detail?.pins?.includes(m.id) ? '取消固定' : '固定记忆'}</button>` : '') +
    (m.senderType === 'user' && m.status !== 'streaming' ? `<button class="msg-mini-btn" data-project-requirement="${m.id}" type="button">${state.detail?.projectRequirements?.includes(m.id) ? '取消项目要求' : '设为项目要求'}</button>` : '') +
    (canRetry ? `<button class="msg-mini-btn" data-retry-msg="${m.id}" title="重试该轮智能体回复" type="button">↻ 重试</button>` : '') +
    (canEditResend ? `<button class="msg-mini-btn" data-edit-resend="${m.id}" title="填回输入框重新编辑发送" type="button">✎ 重发</button>` : '') +
    `<button class="msg-mini-btn" data-copy-msg="${m.id}" title="复制整条消息文本" type="button">复制</button>` +
    (cp ? `<button class="msg-mini-btn" data-restore-cp="${escapeHtml(cp.id)}" title="回滚代码与会话到此处" type="button">↺ 回滚</button>` : '') +
    `<button class="msg-mini-btn" data-fork-msg="${m.id}" title="从此处分叉出独立会话" type="button">⑂ 分叉</button>` +
  `</span>`;

  let atts = [];
  try { atts = JSON.parse(m.attachmentsJson || '[]'); } catch {}

  const attachHtml = atts.length
    ? `<div class="msg-attachments">${atts.map((a) =>
        a.kind === 'image' && a.url
          ? imagePreviewButton(a.url, a.fileName, 'msg-img-thumb')
          : (a.filePath || a.path)
            ? buildRefPillHtml({ label: a.fileName || basename(a.filePath || a.path), rawTarget: a.filePath || a.path })
            : `<span class="msg-file-pill">📄 ${escapeHtml(a.fileName)}</span>`
      ).join('')}</div>`
    : '';

  if (m.senderType === 'user') {
    return `<article class="${cls}" data-msg-id="${m.id}">` +
      `<div class="user-bubble">` +
        `<div class="msg-body">${renderMarkdown(m.content || '')}</div>` +
        attachHtml +
      `</div>` +
      `<div class="msg-footer user-footer">` +
        timeHtml +
        actionsHtml +
      `</div>` +
    `</article>`;
  }

  if (m.senderType === 'system') {
    if (m.senderName === 'model_switch') {
      return `<article class="${cls}" data-msg-id="${m.id}">` +
        `<div class="model-switch-divider">` +
          `<div class="msw-line"></div>` +
          `<div class="msw-body">` +
            `<span class="msw-ico" aria-hidden="true">📦</span>` +
            `<span>${escapeHtml(m.content || '')}</span>` +
            `<span class="msw-info" tabindex="0" data-tip="在聊天过程中切换模型可能会影响回复质量，并重新注入/压缩历史上下文。">ⓘ</span>` +
          `</div>` +
          `<div class="msw-line"></div>` +
        `</div>` +
      `</article>`;
    }
    return `<article class="${cls}" data-msg-id="${m.id}">` +
      `<div class="system-msg-line">` +
        `<span class="system-msg-tag">${escapeHtml(m.senderName || '系统')}</span>` +
        `<div class="msg-body">${renderMarkdown(m.content || '')}</div>` +
      `</div>` +
    `</article>`;
  }

  const msgAvatarHtml = renderCliAvatarHtml({
    agentId: m.senderAgentId || matchedMember?.agentId || '',
    handle: matchedMember?.effectiveHandle || matchedMember?.memberHandle || matchedMember?.agentHandle || '',
    name: m.senderName || matchedMember?.agentName || '',
    color: m.senderColor,
    size: isGroup ? 24 : 20,
    circle: true,
    active: m.status === 'streaming'
  });

  const headHtml = isGroup
    ? `<div class="msg-head">` +
        `<div class="msg-sender">` +
          msgAvatarHtml +
          `<span>${escapeHtml(m.senderName)}</span>` +
          modHtml +
          modelHtml +
          hopHtml +
        `</div>` +
      `</div>`
    : `<div class="msg-head direct-head">` +
        `<div class="msg-sender">` +
          msgAvatarHtml +
          `<span>${escapeHtml(m.senderName)}</span>` +
          modelHtml +
        `</div>` +
      `</div>`;

  const traceHtml = thinkingTrace.summary(m, buildLiveActivityHtml(m));
  const statusLabel = m.status === 'streaming' && !traceHtml ? livePhaseLabel(m, messageTools(m))
    : m.status === 'error' ? '错误'
    : m.status === 'cancelled' ? '已取消' : '';
  const statusHtml = statusLabel ? `<span class="msg-status ${escapeHtml(m.status)}">${escapeHtml(statusLabel)}</span>` : '';
  const directModelMeta = '';
  const hasFooterMeta = !!(metricsHtml || timeHtml || statusHtml);
  const priorityCls = canRetry ? ' has-priority-action' : '';
  const archivedHtml = (isGroup && !state.isRunning)
    ? buildArchivedSummaryCardHtml(state.detail, m.id)
    : '';

  const standaloneBodyHtml = traceHtml ? '' : `<div class="msg-body">${renderMarkdown(m.content || '')}</div>`;

  return `<article class="${cls}${isGroup ? ' group-agent-msg' : ''}" data-msg-id="${m.id}" style="--sender-color:${escapeHtml(m.senderColor || '#6366F1')}">` +
    headHtml +
    traceHtml +
    standaloneBodyHtml +
    attachHtml +
    archivedHtml +
    (canRetry ? agentSwitch.errorActions(m) : '') +
    `<div class="msg-footer agent-footer${priorityCls}">` +
      `<div class="msg-footer-meta">${statusHtml}${directModelMeta}${metricsHtml}${timeHtml}${hasFooterMeta ? '' : ''}</div>` +
      actionsHtml +
    `</div>` +
  `</article>`;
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

function updateMessageElement(msg, patchKind = 'full') {
  if ($('timelineWrap').hidden) {
    $('heroView').hidden = true;
    $('timelineWrap').hidden = false;
    renderMentionChips();
  }
  const tl = $('timeline');
  const welcomeCard = tl.querySelector('.group-welcome-card');
  if (welcomeCard) welcomeCard.remove();
  const stickToBottom = isTimelineNearBottom() || msg.senderType === 'user';
  const existing = document.querySelector(`[data-msg-id="${msg.id}"]`);

  if (existing && patchKind !== 'full' && msg.status === 'streaming') {
    const tools = messageTools(msg);
    const hasTrace = thinkingTrace.hasTrace(msg);
    if (!hasTrace) {
      if (patchKind === 'text') {
        const body = existing.querySelector(':scope > .msg-body');
        if (body) body.innerHTML = renderMarkdown(msg.content || '');
      }
      const label = existing.querySelector('.msg-status.streaming');
      if (label) {
        const value = livePhaseLabel(msg, tools);
        if (value !== label.textContent) label.textContent = value;
      }
    } else {
      // One animation frame can contain text, thinking and tools in any order.
      let title = existing.querySelector('.trace-title');
      if (!title) {
        existing.querySelector(':scope > .msg-body')?.remove();
        existing.querySelector('.msg-status.streaming')?.remove();
        existing.querySelector('.msg-head')?.insertAdjacentHTML('afterend', thinkingTrace.summary(msg, buildLiveActivityHtml(msg)));
        title = existing.querySelector('.trace-title');
      } else if (title.textContent === '执行轨迹' && msg.thinking?.trim()) {
        title.textContent = '思考过程';
      }
      const label = existing.querySelector('.live-phase-title, .msg-status.streaming');
      if (label) {
        const value = livePhaseLabel(msg, tools);
        if (value !== label.textContent) label.textContent = value;
      }
      thinkingTrace.restore(msg, existing);
    }
  } else {
    const html = renderMessageCard(msg);
    if (existing) existing.outerHTML = html;
    else tl.insertAdjacentHTML('beforeend', html);
    thinkingTrace.restore(msg, tl.querySelector(`[data-msg-id="${msg.id}"]`));
  }
  if (stickToBottom) tl.scrollTop = tl.scrollHeight;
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
        `<button class="btn btn-danger btn-xs" data-resolve-apr="${escapeHtml(a.id)}" data-apr-ok="false" type="button">拒绝</button>` +
        `<button class="btn btn-primary btn-xs" data-resolve-apr="${escapeHtml(a.id)}" data-apr-ok="true" type="button">允许执行</button>` +
      `</div>` +
    `</div>`
  ).join('');
}

// ---- SSE Live Events ----

function connectSse(convId) {
  const es = new EventSource(`/api/conversations/${convId}/events`);
  state.eventSource = es;
  const redraws = new Map();
  let frame = 0;
  function scheduleRedraw(msg, kind) {
    const previous = redraws.get(msg.id);
    redraws.set(msg.id, previous === 'text' ? previous : kind);
    if (frame) return;
    frame = requestAnimationFrame(() => {
      frame = 0;
      if (state.eventSource !== es || state.activeId !== convId) return;
      for (const [id, patch] of redraws) {
        const current = findMsg(id);
        if (current?.status === 'streaming') updateMessageElement(current, patch);
      }
      redraws.clear();
      dispatchHub?.sync({ isGroup: state.detail?.conversation?.kind === 'group', isRunning: state.isRunning, detail: state.detail });
    });
  }
  function listen(type, handle) {
    es.addEventListener(type, e => {
      if (state.eventSource === es && state.activeId === convId) handle(e);
    });
  }
  listen('sync', e => {
    const next = JSON.parse(e.data);
    const previous = state.detail;
    if (previous?.hasNewer)
      Object.assign(next, { messages: previous.messages, checkpoints: previous.checkpoints, hasOlder: previous.hasOlder, hasNewer: true });
    const tl = $('timeline');
    const scroll = tl.scrollTop;
    const atBottom = tl.scrollHeight - tl.clientHeight - scroll < 40;
    state.detail = next;
    state.isRunning = next.running;
    renderActiveConversation();
    scheduleComposerUsageRefresh();
    if (!atBottom) tl.scrollTop = scroll;
  });
  function upsertMessage(msg) {
    const d = state.detail;
    const index = d.messages.findIndex(m => m.id === msg.id);
    if (index >= 0) d.messages[index] = msg;
    else if (d.hasNewer) return;
    else d.messages.push(msg);
    if (d.messages.length > 50) {
      const removed = d.messages.shift();
      d.checkpoints = (d.checkpoints || []).filter(c => c.messageId !== removed.id);
      d.hasOlder = true;
      renderTimeline();
    } else {
      updateMessageElement(msg);
      if (index < 0) {
        for (const previous of d.messages) {
          if (previous.id < msg.id && previous.senderType === 'agent' && ['error', 'cancelled'].includes(previous.status))
            updateMessageElement(previous);
        }
      }
    }

    if (d.messages.length >= 1) {
      closeWorkspacePopover();
      updateWorkspaceBreadcrumb();
      if (d.conversation?.kind === 'group') {
        const wsBtn = $('groupBannerWsBtn');
        if (wsBtn && !wsBtn.classList.contains('ws-locked')) {
          wsBtn.disabled = true;
          wsBtn.classList.add('ws-locked');
          const caret = wsBtn.querySelector('.pill-caret');
          if (caret) caret.textContent = '🔒';
          wsBtn.title = '对话已开始，当前工作区已锁定（如需切换请在左侧工作区新建对话）';
        }
        if ($('groupWsLockHint')) $('groupWsLockHint').hidden = false;
      }
    }
  }

  listen('members_changed', (e) => {
    const { members, notify, reason } = JSON.parse(e.data);
    if (state.activeId !== convId || !state.detail) return;
    state.detail.members = members;
    renderActiveConversation();
    if (notify && reason !== 'manual') showToast('已切换执行智能体');
    loadConversations().catch(() => {});
  });

  listen('room_status', (e) => {
    const data = JSON.parse(e.data);
    const wasRunning = state.isRunning;
    state.isRunning = !!data.running;
    if (wasRunning && !state.isRunning) scheduleComposerUsageRefresh();
    const convItem = state.conversations.find((c) => c.conversation.id === convId);
    if (convItem) convItem.running = state.isRunning;
    updateRunningUi();
    renderConversationLists();
    const isGroup = state.detail?.conversation?.kind === 'group';
    dispatchHub?.sync({ isGroup, isRunning: state.isRunning, detail: state.detail });
    if (wasRunning && !state.isRunning && isGroup) {
      const lastAgent = [...(state.detail?.messages || [])].reverse().find((m) => m.senderType === 'agent');
      if (lastAgent) updateMessageElement(lastAgent, 'full');
    }
  });

  listen('message_started', (e) => {
    const msg = JSON.parse(e.data);
    upsertMessage(msg);
    updateRunningUi();
    dispatchHub?.sync({ isGroup: state.detail?.conversation?.kind === 'group', isRunning: state.isRunning, detail: state.detail });
  });

  listen('text_delta', (e) => {
    const { messageId, delta, sepLen = 0 } = JSON.parse(e.data);
    const prevPhase = liveMsgPhases.get(messageId) || { startedAtMs: Date.now() };
    liveMsgPhases.set(messageId, { ...prevPhase, phase: 'responding' });
    const msg = findMsg(messageId);
    if (!msg) return;
    msg.content += delta;
    thinkingTrace.textDelta(msg, delta, sepLen);
    if (state.isRunning) {
      const streaming = (state.detail?.messages || []).filter(item => item.senderType === 'agent' && item.status === 'streaming');
      renderComposerRunStatus(streaming);
    }
    scheduleRedraw(msg, 'text');
  });

  listen('thinking_delta', (e) => {
    const { messageId, delta } = JSON.parse(e.data);
    const msg = findMsg(messageId);
    if (!msg) return;
    msg.thinking = (msg.thinking || '') + delta;
    thinkingTrace.thinkingDelta(msg, delta);
    const prev = liveMsgPhases.get(messageId) || { startedAtMs: Date.now() };
    if (prev.phase !== 'thinking') liveMsgPhases.set(messageId, { ...prev, phase: 'thinking' });
    scheduleRedraw(msg, 'thinking');
  });

  listen('agent_phase', (e) => {
    const { messageId, phase } = JSON.parse(e.data);
    const prev = liveMsgPhases.get(messageId) || { startedAtMs: Date.now() };
    liveMsgPhases.set(messageId, { ...prev, phase });
    const msg = findMsg(messageId);
    if (msg) scheduleRedraw(msg, 'phase');
  });

  function handleTool(e) {
    const { messageId, tool } = JSON.parse(e.data);
    const msg = findMsg(messageId);
    if (!msg) return;
    thinkingTrace.toolUpdate(msg, tool);
    if (e.type === 'tool_call') renderComposerRunSummary();
    const prev = liveMsgPhases.get(messageId) || { startedAtMs: Date.now() };
    liveMsgPhases.set(messageId, { ...prev, phase: 'tool' });
    scheduleRedraw(msg, 'tool');
  }
  listen('tool_call', handleTool);
  listen('tool_result', handleTool);

  listen('message_completed', (e) => {
    const msg = JSON.parse(e.data);
    liveMsgPhases.delete(msg.id);
    redraws.delete(msg.id);
    upsertMessage(msg);
    updateRunningUi();
    scheduleComposerUsageRefresh();
    dispatchHub?.sync({ isGroup: state.detail?.conversation?.kind === 'group', isRunning: state.isRunning, detail: state.detail });
  });

  listen('message_deleted', (e) => {
    const { messageId } = JSON.parse(e.data);
    thinkingTrace.discard(messageId);
    if (state.detail?.messages) {
      state.detail.messages = state.detail.messages.filter((m) => m.id !== messageId);
    }
    document.querySelector(`[data-msg-id="${messageId}"]`)?.remove();
    scheduleComposerUsageRefresh();
    updateScrollBottomButton();
  });

  listen('checkpoint_created', (e) => {
    const cp = JSON.parse(e.data);
    state.detail.checkpoints = state.detail.checkpoints || [];
    if (!findMsg(cp.messageId)) return;
    if (!state.detail.checkpoints.some(x => x.id === cp.id)) state.detail.checkpoints.push(cp);
    const targetMsg = findMsg(cp.messageId);
    if (targetMsg) updateMessageElement(targetMsg);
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
    const handle = m.effectiveHandle || m.memberHandle || m.agentHandle;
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
        const res = await api(`/api/conversations/${room}/resume?triggerId=${progress.triggerId}&mode=${encodeURIComponent(mode)}${extraParam}`, { method: 'POST' });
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
  const recovered = items.filter(item => item.recovered).length;
  const primaryLabel = state.isRunning ? '⚡ 立即插话' : recovered ? '继续发送' : '▶ 立即发送';
  const primaryTip = state.isRunning
    ? '立即中止当前执行并发送此条插话'
    : '立即发送此条消息';
  const hint = state.isRunning
    ? '当前步骤完成后自动插话，或点 ⚡ 立即打断'
    : '队列尚有待发送消息，可点击立即发送或撤回编辑';

  strip.innerHTML =
    `<div class="queued-strip-head">` +
      `<span class="queued-strip-title">${recovered ? `恢复待发 ${recovered} 条` : `待发送队列 (${items.length})`}</span>` +
      `<span class="queued-strip-hint">${escapeHtml(hint)}</span>` +
    `</div>` +
    `<div class="queued-strip-list">` +
      items.map((item, idx) => {
        const preview = String(item.content || '').replace(/\s+/g, ' ').trim();
        const attCount = (item.filePaths?.length || 0) + (item.attachments?.length || 0);
        return `<div class="queued-item-row" data-queue-id="${escapeHtml(item.id)}">` +
          `<span class="queued-item-idx">#${idx + 1}</span>` +
          `<span class="queued-item-text" title="${escapeHtml(item.content || '')}">${escapeHtml(preview || '(仅附件)')}</span>` +
          (attCount > 0 ? `<span class="queued-item-att">📎 ${attCount}</span>` : '') +
          `<span class="queued-item-actions">` +
            `<button class="queued-act-btn is-interject" data-queue-interject="${escapeHtml(item.id)}" title="${escapeHtml(primaryTip)}" type="button">${primaryLabel}</button>` +
            `<button class="queued-act-btn" data-queue-edit="${escapeHtml(item.id)}" title="撤回至输入框继续编辑" type="button">✎ 改写</button>` +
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

function renderComposerRunStatus(streamingMessages) {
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
  $('groupActiveNames').textContent = state.isRunning ? (state.detail?.messages || [])
    .filter(m => m.status === 'streaming').map(m => m.senderName).join(' · ') : '';
  $('btnStop').hidden = !state.isRunning;
  $('runningIndicator').hidden = !state.isRunning;
  const composerStop = $('btnComposerStop');
  if (composerStop) composerStop.hidden = !state.isRunning;
  const interjectBtn = $('btnInterjectNow');
  if (interjectBtn) interjectBtn.hidden = !state.isRunning;

  const sendBtn = $('btnSend');
  if (sendBtn) {
    sendBtn.classList.remove('is-stopping');
    sendBtn.classList.toggle('is-queue-mode', state.isRunning);
    const sendShortcut = state.settings?.sendOnEnter ? 'Enter' : 'Ctrl+Enter';
    const tip = state.isRunning
      ? `排队发送 (${sendShortcut}) · 本步结束后自动插话；点 ⚡ 立即打断插话`
      : `发送消息 (${sendShortcut})`;
    sendBtn.removeAttribute('title');
    sendBtn.setAttribute('data-tip', tip);
    sendBtn.setAttribute('aria-label', tip);
    sendBtn.innerHTML = '<svg width="15" height="15" viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M8 12.5V3.5M4 7.5l4-4 4 4"/></svg>';
  }
  renderQueuedMessages();
  const streamingMsgs = (state.detail?.messages || []).filter((m) => m.senderType === 'agent' && m.status === 'streaming');
  if (state.isRunning && !composerRunStartedAt) {
    const starts = streamingMsgs.map(msg => Date.parse(msg.createdAt)).filter(Number.isFinite);
    composerRunStartedAt = starts.length ? Math.min(...starts) : Date.now();
  } else if (!state.isRunning) {
    composerRunStartedAt = 0;
  }
  renderComposerRunStatus(streamingMsgs);
  renderComposerMetrics();
  if (state.isRunning) ensureLiveElapsedTicker();
  document.querySelectorAll('#groupBannerRoster .group-roster-pill').forEach((pill) => {
    const shell = pill.querySelector('.avatar-shell');
    if (!shell) return;
    const aid = pill.dataset.rosterAgentId || '';
    const rName = pill.dataset.rosterName || '';
    const active = state.isRunning && streamingMsgs.some((m) =>
      (aid && m.senderAgentId === aid) || (rName && m.senderName === rName)
    );
    shell.classList.toggle('is-active', active);
  });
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

  const newTab = { id: `tool:${norm}`, kind: norm, title: meta.title, badge: meta.badge, badgeCls: '' };
  const activeTab = getActiveWorkbenchTab();
  if (activeTab && activeTab.kind === 'newtab') {
    const idx = workbench.tabs.indexOf(activeTab);
    workbench.tabs[idx] = newTab;
  } else {
    workbench.tabs.push(newTab);
  }
  activateWorkbenchTab(newTab.id, { ensureOpen: true });
}

function openWorkbenchNewTab() {
  const existingEmpty = workbench.tabs.find((t) => t.kind === 'newtab');
  if (existingEmpty) {
    activateWorkbenchTab(existingEmpty.id, { ensureOpen: true });
    return;
  }
  const tab = { id: `newtab:${workbench.newTabSeq++}`, kind: 'newtab', title: '新标签页', badge: '+', badgeCls: '' };
  workbench.tabs.push(tab);
  activateWorkbenchTab(tab.id, { ensureOpen: true });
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

function buildAgentModelOptionsHtml(a, currentModel, includeCustomOpt = true, emptyPrefix = null) {
  const avail = Array.isArray(a?.availableModels) ? a.availableModels : [];
  const compatProviders = (a && !isModelProvider(a)) ? getCompatibleProvidersForAgent(a) : [];
  let defaultLabel;
  if (emptyPrefix) {
    const fallback = modelDisplayName(a?.defaultModel || a?.cliDefaultModel, a);
    defaultLabel = fallback
      ? `${escapeHtml(emptyPrefix)} (${escapeHtml(fallback)})`
      : escapeHtml(emptyPrefix);
  } else {
    defaultLabel = a?.cliDefaultModel
      ? `跟随 CLI 默认 (${escapeHtml(modelDisplayName(a.cliDefaultModel, a))})`
      : '跟随 CLI 默认';
  }
  const cur = (currentModel || '').trim();
  const providerGroups = [];
  const allRoutes = new Set(avail.map((m) => String(m.id || '').toLowerCase()));
  for (const p of compatProviders) {
    const pModels = getProviderModelIds(p);
    if (!pModels.length) continue;
    const opts = pModels.map((m) => {
      const route = encodeProviderModelRoute(p.id, m.id);
      allRoutes.add(route.toLowerCase());
      return { value: route, label: m.label || m.id };
    });
    providerGroups.push({
      label: `提供方 · ${p.name} (${providerProtocolLabel(p.protocol)})`,
      options: opts
    });
  }
  const inList = !cur || allRoutes.has(cur.toLowerCase());

  let html = `<option value="" ${!cur ? 'selected' : ''}>${defaultLabel}</option>`;
  const nativeOptionsHtml = avail.map((m) => {
    const isSel = cur && m.id.toLowerCase() === cur.toLowerCase();
    const disp = m.label && m.label !== m.id ? `${m.label}` : m.id;
    const tag = m.isCliDefault ? ' ★ 默认' : '';
    return `<option value="${escapeHtml(m.id)}" ${isSel ? 'selected' : ''}>${escapeHtml(disp + tag)}</option>`;
  }).join('');
  if (providerGroups.length > 0 && avail.length > 0) {
    html += `<optgroup label="本地 CLI 原生模型">${nativeOptionsHtml}</optgroup>`;
  } else {
    html += nativeOptionsHtml;
  }
  for (const pg of providerGroups) {
    const pgOpts = pg.options.map((o) => {
      const isSel = cur && o.value.toLowerCase() === cur.toLowerCase();
      return `<option value="${escapeHtml(o.value)}" ${isSel ? 'selected' : ''}>${escapeHtml(o.label)}</option>`;
    }).join('');
    html += `<optgroup label="${escapeHtml(pg.label)}">${pgOpts}</optgroup>`;
  }
  if (cur && !inList && !includeCustomOpt) {
    html += `<option value="${escapeHtml(cur)}" selected>${escapeHtml(modelDisplayName(cur, a))} (自定义)</option>`;
  }
  if (includeCustomOpt) {
    html += `<option value="__custom__" ${cur && !inList ? 'selected' : ''}>✎ 手动输入自定义模型 ID…</option>`;
  }
  return { html, isCustomSelected: !!(cur && !inList) };
}

const pendingMemberFields = new Map();
let restoringMemberFields = false;
function renderMembersPaneFromList(members, isDraft = false) {
  restoringMemberFields = true;
  const focused = document.activeElement;
  const focusedKey = focused?.matches?.('[data-name-member], [data-role-member]')
    ? `${state.activeId}:${focused.dataset.nameMember || focused.dataset.roleMember}:${focused.hasAttribute('data-name-member') ? 'name' : 'role'}`
    : null;
  const focusState = focusedKey ? { key: focusedKey, start: focused.selectionStart,
    end: focused.selectionEnd, direction: focused.selectionDirection } : null;
  const addBox = document.querySelector('#tabMembers .drawer-add-box');
  if (addBox) addBox.hidden = isDraft && state.draftRoom?.kind !== 'group';
  const usable = getExecutableAgents();
  const canRemoveMember = (members || []).length > 1;
  const removeTitle = canRemoveMember ? '移除此角色' : '至少保留 1 位角色';

  $('memberList').innerHTML = (members || []).map((m, idx) => {
    const agent = state.agents.find((a) => a.id === m.agentId);
    const { html: modelOpts } = buildAgentModelOptionsHtml(agent, m.modelOverride || '', false, '跟随全局默认');
    const effName = m.effectiveName || m.displayName || m.agentName;
    const effHandle = m.effectiveHandle || m.memberHandle || m.agentHandle;
    const viaCli = m.displayName && m.displayName !== m.agentName
      ? `<span style="color:var(--text-muted);font-size:11px;">(${escapeHtml(m.agentName)})</span>`
      : '';
    const authWarn = m.agentAuthStatus === 'logged_out'
      ? `<span class="auth-badge logged-out" style="margin-left:4px;">未登录</span>`
      : '';
    const agentIsUsable = usable.some((a) => a.id === m.agentId);
    const unavailableReason = (agent && isModelProvider(agent)) ? '仅作模型提供方，请改选本地 CLI' : '不可用，请改选';
    const unavailableOpt = m.agentId && !agentIsUsable
      ? `<option value="${escapeHtml(m.agentId)}" selected disabled>${escapeHtml(formatAgentOptionLabel(agent || { name: m.agentName || m.agentId }))} (${unavailableReason})</option>`
      : '';
    const agentOpts = unavailableOpt +
      usable.map((a) => `<option value="${escapeHtml(a.id)}" ${a.id === m.agentId ? 'selected' : ''}>${escapeHtml(formatAgentOptionLabel(a))}</option>`).join('');

    const memberAvHtml = renderCliAvatarHtml({
      agentId: m.agentId,
      handle: effHandle,
      name: m.agentName || effName,
      color: m.agentColor,
      size: 20,
      circle: true,
      active: false
    });

    if (isDraft) {
      return `<div class="member-card">` +
        `<div class="member-card-head">` +
          `<span style="display:flex;align-items:center;gap:6px;flex-wrap:wrap;">${memberAvHtml}${escapeHtml(effName)} ${viaCli}<span style="color:var(--text-muted);font-weight:400">@${escapeHtml(effHandle)}</span>${authWarn}</span>` +
          `<span>${m.isModerator ? '★ 主持人' : ''}</span>` +
        `</div>` +
        `<div class="member-edit-row">` +
          `<input class="input-compact" data-draft-name-idx="${idx}" value="${escapeHtml(m.displayName || '')}" placeholder="角色名（可选）" title="成员角色显示名" />` +
          `<input class="input-compact" data-draft-handle-idx="${idx}" value="${escapeHtml(effHandle)}" placeholder="@别名" title="成员 @ 提及别名" />` +
        `</div>` +
        `<div class="member-agent-wrap"><select class="select-full member-agent-select" data-draft-agent-idx="${idx}" title="切换此角色绑定的智能体 CLI">${agentOpts}</select></div>` +
        `<input class="input-compact member-role-input" data-draft-role-idx="${idx}" value="${escapeHtml(m.rolePrompt || '')}" placeholder="职责设定…" />` +
        (agent ? `<div class="member-model-wrap"><select class="select-full member-model-select" data-draft-model-idx="${idx}" title="调整此角色的模型">${modelOpts}</select></div>` : '') +
        `<div class="rc-desc member-capabilities">${escapeHtml(agentCapabilities(agent))}</div>` +
        `<div class="member-card-actions">` +
          `<button class="btn btn-ghost btn-xs" data-draft-mod-idx="${idx}" type="button">${m.isModerator ? '已是主持人' : '设为主持人'}</button>` +
          `<button class="btn btn-danger btn-xs" data-draft-del-idx="${idx}" ${canRemoveMember ? '' : 'disabled'} title="${removeTitle}" type="button">移除</button>` +
        `</div>` +
      `</div>`;
    }
    return `<div class="member-card" data-member-id="${escapeHtml(m.id)}">` +
      `<div class="member-card-head">` +
        `<span style="display:flex;align-items:center;gap:6px;flex-wrap:wrap;">${memberAvHtml}${escapeHtml(effName)} ${viaCli}<span style="color:var(--text-muted);font-weight:400">@${escapeHtml(effHandle)}</span>${authWarn}</span>` +
        `<span>${m.isModerator ? '★ 主持人' : ''}</span>` +
      `</div>` +
      `<div class="member-edit-row">` +
        `<input class="input-compact" data-name-member="${escapeHtml(m.id)}" value="${escapeHtml(m.displayName || '')}" placeholder="角色名（可选）" title="成员角色显示名" />` +
        `<input class="input-compact" data-handle-member="${escapeHtml(m.id)}" value="${escapeHtml(effHandle)}" placeholder="@别名" title="成员 @ 提及别名" />` +
      `</div>` +
      `<div class="member-agent-wrap"><select class="select-full member-agent-select" data-member-agent-id="${escapeHtml(m.id)}" title="更换底层智能体 CLI（自动继承上下文）">${agentOpts}</select></div>` +
      `<input class="input-compact member-role-input" data-role-member="${escapeHtml(m.id)}" value="${escapeHtml(m.rolePrompt)}" placeholder="职责设定（如：只负责审查并发安全）" />` +
      (agent ? `<div class="member-model-wrap"><select class="select-full member-model-select" data-member-model-id="${escapeHtml(m.id)}" title="仅为当前会话切换此角色使用的模型">${modelOpts}</select></div>` : '') +
      `<div class="rc-desc member-capabilities">${escapeHtml(agentCapabilities(agent))}</div>` +
      `<div class="member-card-actions">` +
        `<div style="display:flex;gap:6px;">` +
          `<button class="btn btn-ghost btn-xs" data-set-mod="${escapeHtml(m.id)}" type="button">${m.isModerator ? '已是主持人' : '设为主持人'}</button>` +
          `<button class="btn btn-ghost btn-xs" data-reset-sess="${escapeHtml(m.id)}" type="button" title="清空该成员的 CLI 会话记忆">重置上下文</button>` +
        `</div>` +
        `<button class="btn btn-danger btn-xs" data-remove-member="${escapeHtml(m.id)}" ${canRemoveMember ? '' : 'disabled'} title="${removeTitle}" type="button">移除</button>` +
      `</div>` +
    `</div>`;
  }).join('');
  try {
    initCustomSelects();
    for (const [key, edit] of pendingMemberFields) {
      if (!key.startsWith(`${state.activeId}:`)) continue;
      const input = [...$('memberList').querySelectorAll('[data-name-member], [data-role-member]')]
        .find(el => `${state.activeId}:${el.dataset.nameMember || el.dataset.roleMember}:${el.hasAttribute('data-name-member') ? 'name' : 'role'}` === key);
      if (!input) continue;
      if (input.value === edit.value) { pendingMemberFields.delete(key); continue; }
      input.value = edit.value;
    }
    if (focusState) {
      const input = [...$('memberList').querySelectorAll('[data-name-member], [data-role-member]')]
        .find(el => `${state.activeId}:${el.dataset.nameMember || el.dataset.roleMember}:${el.hasAttribute('data-name-member') ? 'name' : 'role'}` === focusState.key);
      if (input) {
        input.focus({ preventScroll: true });
        input.setSelectionRange(focusState.start, focusState.end, focusState.direction);
      }
    }
  } finally { restoringMemberFields = false; }
}

function renderMembersPane() {
  const d = state.detail;
  if (!d) {
    if (state.draftRoom) renderMembersPaneFromList(state.draftRoom.members, true);
    return;
  }
  renderMembersPaneFromList(d.members, false);
  if (d.conversation.kind === 'group') {
    renderGroupRoomChrome({
      title: d.conversation.title,
      groupMode: d.conversation.groupMode,
      maxAutoHops: d.conversation.maxAutoHops,
      requireStageApproval: !!d.conversation.requireStageApproval,
      workspacePath: d.conversation.workspacePath,
      useWorktree: !!d.conversation.worktreePath,
      branchName: d.conversation.branchName,
      members: d.members,
      isDraft: false
    });
  }
}

function renderTasksPane() {
  const d = state.detail;
  if (!d) return;
  const dependencies = $('taskDependencies');
  const selected = new Set([...dependencies.querySelectorAll(':checked')].map(input => input.value));
  const tasks = d.tasks.filter(t => t.parentAgentId !== 'arena');
  $('taskPrerequisites').hidden = !tasks.length;
  dependencies.innerHTML = tasks.map(t => `<label class="checkbox-row"><input type="checkbox" value="${escapeHtml(t.id)}" ${selected.has(t.id) ? 'checked' : ''}>${escapeHtml(t.title)}</label>`).join('');
  if (d.tasks.length === 0) {
    $('taskList').innerHTML = `<div style="font-size:12px;color:var(--text-muted)">暂无子任务记录。Agent 回复中输出 &lt;&lt;&lt;DELEGATE&gt;&gt;&gt; 或在此手动派发。</div>`;
    return;
  }
  const groups = ['待执行','进行中','需处理','待验收','已完成'];
  const stage = t => ({queued:0, running:1, failed:2, cancelled:2, completed:t.accepted || t.parentAgentId === 'arena' ? 4 : 3})[t.status] ?? 2;
  const card = t =>
    `<div class="task-card">` +
      `<div class="task-card-head">` +
        `<span>${escapeHtml(t.title)}</span>` +
        `<span class="branch-badge">${escapeHtml(t.status)}</span>` +
      `</div>` +
      `<div style="font-size:12px;color:var(--text-muted);margin-top:4px;">执行者: ${escapeHtml(t.targetAgentName)}${t.branchName ? ` · 分支 ${escapeHtml(t.branchName)}` : ''}</div>` +
      (t.dependencies?.length ? `<div class="rc-desc">依赖 ${escapeHtml(t.dependencies.map(id => tasks.find(other => other.id === id)?.title || '已移除').join('、'))}</div>` : '') +
      (t.resultSummary ? `<details><summary>执行结果</summary>${escapeHtml(t.resultSummary)}</details>` : '') +
      (t.previousResult ? `<details><summary>上次结果</summary>${escapeHtml(t.previousResult)}</details>` : '') +
      `<div style="display:flex;gap:8px;margin-top:6px;">` +
        (t.childConversationId ? `<button class="btn btn-ghost btn-xs" data-jump-conv="${escapeHtml(t.childConversationId)}" type="button">查看子线程</button>` : '') +
        (t.status === 'running' ? `<button class="btn btn-danger btn-xs" data-cancel-task="${escapeHtml(t.id)}" type="button">取消</button>` : '') +
        (t.parentAgentId !== 'arena' && [2,3].includes(stage(t)) ? `<button class="btn btn-primary btn-xs" data-step="${escapeHtml(t.id)}" data-accept="${stage(t) === 3}" type="button">${stage(t) === 3 ? '验收通过' : '重试此步'}</button>` : '') +
      `</div>` +
    `</div>`;
  $('taskList').innerHTML = groups.map((label,i) => {
    const rows = d.tasks.filter(t => stage(t) === i);
    return `<section><div class="section-header">${label} · ${rows.length}</div>${rows.map(card).join('')}</section>`;
  }).join('');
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
    const res = await api('/api/terminal/exec', {
      method: 'POST',
      body: JSON.stringify({
        runId,
        conversationId,
        workingDirectory: cwd,
        command: clean
      })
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

let fileSearchSeq = 0;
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
  const seq = ++fileSearchSeq;
  const pos = textarea.selectionStart;
  const before = textarea.value.slice(0, pos);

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
    if (modelItems.length === 0) {
      mState.open = false; popup.hidden = true; return;
    }
    mState.open = true;
    mState.mode = 'slash';
    mState.startIndex = pos - modelMatch[0].replace(/^\n/, '').length;
    mState.items = modelItems;
    mState.activeIdx = 0;
    renderComposerPopup(popup, mState);
    return;
  }

  // Check "/" slash commands at start of text or line
  const slashMatch = before.match(/(?:^|\n)(\/[a-zA-Z0-9_-]*)$/);
  if (slashMatch) {
    const q = slashMatch[1].toLowerCase();
    const matched = SLASH_COMMANDS.filter((c) => c.cmd.toLowerCase().startsWith(q));
    if (matched.length === 0) {
      mState.open = false; popup.hidden = true; return;
    }
    mState.open = true;
    mState.mode = 'slash';
    mState.startIndex = pos - slashMatch[1].length;
    mState.items = matched.map((c) => ({ kind: 'slash', cmd: c.cmd, desc: c.desc, cmdKind: c.kind }));
    mState.activeIdx = 0;
    renderComposerPopup(popup, mState);
    return;
  }

  // Check "@" mention (agents + project files)
  const atMatch = before.match(/(?:^|[\s(（])@([a-zA-Z0-9_\-./\\\u4e00-\u9fa5]*)$/);
  if (!atMatch) {
    mState.open = false;
    popup.hidden = true;
    return;
  }

  const query = atMatch[1].toLowerCase();
  const activeConvMembers = state.detail?.members || state.draftRoom?.members || null;
  const activeIsGroup = state.detail
    ? state.detail.conversation.kind === 'group'
    : state.draftRoom?.kind === 'group';
  const agentCandidates = (activeConvMembers
    ? [
        ...activeConvMembers.map((m) => ({
          kind: 'agent',
          handle: m.effectiveHandle || m.memberHandle || m.agentHandle,
          label: m.effectiveName || m.displayName || m.agentName,
          color: m.agentColor
        })),
        ...(activeIsGroup ? [{ kind: 'agent', handle: 'all', label: '全体成员', color: '#6366F1' }] : [])
      ]
    : [
        ...getExecutableAgents().map((a) => ({ kind: 'agent', handle: a.handle, label: a.name, color: a.color })),
        { kind: 'agent', handle: 'all', label: '全体成员', color: '#6366F1' }
      ])
    .filter((c) => c.handle.toLowerCase().includes(query) || c.label.toLowerCase().includes(query));

  let fileCandidates = [];
  const ws = currentWorkspacePath();
  if (ws) {
    try {
      const files = await api(`/api/workspace/files?workspacePath=${encodeURIComponent(ws)}&q=${encodeURIComponent(query)}&limit=10`);
      fileCandidates = files.map((f) => ({ kind: 'file', path: f.relativePath, isDir: f.isDirectory }));
    } catch {}
  }

  if (seq !== fileSearchSeq || textarea.selectionStart !== pos || currentWorkspacePath() !== ws) return;
  const combined = [...agentCandidates, ...fileCandidates];
  if (combined.length === 0) {
    mState.open = false;
    popup.hidden = true;
    return;
  }

  mState.open = true;
  mState.mode = 'mention';
  mState.startIndex = pos - atMatch[1].length - 1;
  mState.items = combined;
  mState.activeIdx = 0;
  renderComposerPopup(popup, mState);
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
  mState.open = false;
  popup.hidden = true;

  if (choice.kind === 'slash') {
    if (choice.cmdKind === 'fill') {
      textarea.setRangeText(choice.cmd, mState.startIndex, end, 'end');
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
    }
    return;
  }

  if (choice.kind === 'agent') {
    const insert = `@${choice.handle} `;
    textarea.value = textarea.value.slice(0, mState.startIndex) + insert + textarea.value.slice(end);
    const nextPos = mState.startIndex + insert.length;
    textarea.setSelectionRange(nextPos, nextPos);
    textarea.focus();
    return;
  }

  // Project file selection: remove "@query", add to pendingFiles strip cleanly
  textarea.value = textarea.value.slice(0, mState.startIndex) + textarea.value.slice(end);
  if (!state.pendingFiles.includes(choice.path)) {
    state.pendingFiles.push(choice.path);
    renderAttachmentStrips();
    workspace.persist();
  }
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
  const res = await api(`/api/conversations/${state.activeId}/slash`, {
    method: 'POST',
    body: JSON.stringify({ command: trimmed })
  });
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
      const ref = await api('/api/attachments/' + (isImage ? 'image' : 'file'), {
        method: 'POST', body: JSON.stringify(payload)
      });
      destination.attachments.push(ref);
    } catch (error) {
      if (!error.reported) showToast(error.message || '附件上传失败', 'error');
    } finally {
      destination.uploads--;
      if (composerDraft() === destination) {
        renderAttachmentStrips();
        workspace.persist();
      } else if (drafts.get(key) === destination) workspace.saveDraft(projectPath, room, destination);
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

function renderRoleSlotsInto(container, prefix, roles, { allowAutoAgent = false } = {}) {
  const usable = getExecutableAgents();
  const catalog = getTeamRoleCatalog();
  const defaultLead = findBuiltInRoleByKey('lead') || catalog[0];
  const defaultCoder = findBuiltInRoleByKey('coder') || catalog[1] || defaultLead;
  const safeRoles = Array.isArray(roles) && roles.length > 0
    ? roles
    : (usable.length > 0
      ? usable.slice(0, 2).map((a, idx) => {
          const defRole = idx === 0 ? defaultLead : defaultCoder;
          return {
            roleKey: defRole.key,
            roleTitle: defRole.title,
            handle: defRole.defaultHandle,
            agentId: a.id,
            modelOverride: '',
            rolePrompt: defRole.defaultPrompt,
            isModerator: idx === 0
          };
        })
      : [{
          roleKey: defaultLead.key,
          roleTitle: defaultLead.title,
          handle: defaultLead.defaultHandle,
          agentId: '',
          modelOverride: '',
          rolePrompt: defaultLead.defaultPrompt,
          isModerator: true
        }]);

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
    const unavailReason = (selectedAgent && isModelProvider(selectedAgent)) ? '仅作模型提供方，请改选本地 CLI' : '不可用，请改选';
    const unavailableOpt = resolvedAgentId && !usable.some((a) => a.id === resolvedAgentId)
      ? `<option value="${escapeHtml(resolvedAgentId)}" selected disabled>${escapeHtml(formatAgentOptionLabel(selectedAgent || { name: resolvedAgentId }))} (${unavailReason})</option>`
      : '';
    const agentOpts = (allowAutoAgent ? `<option value="" ${!resolvedAgentId ? 'selected' : ''}>自动分配（按可用智能体）</option>` : '') +
      unavailableOpt +
      usable.map((a) => `<option value="${escapeHtml(a.id)}" ${a.id === resolvedAgentId ? 'selected' : ''}>${escapeHtml(a.name)} (@${escapeHtml(a.handle)})</option>`).join('');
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

function collectRoleSlotsFrom(container, prefix) {
  const rows = [...container.querySelectorAll(`.team-role-slot[data-slot-prefix="${prefix}"]`)];
  const checkedMod = container.querySelector(`input[name="${prefix}SlotMod"]:checked`)?.value;
  return rows.map((row, idx) => {
    const roleSel = row.querySelector('[data-slot-role]');
    const roleVal = roleSel?.value || '';
    const builtIn = roleVal && roleVal !== '__legacy__' ? findBuiltInRoleByKey(roleVal) : null;
    const selectedOpt = roleSel?.options?.[roleSel.selectedIndex];
    const roleKey = builtIn ? builtIn.key : '';
    const roleTitle = builtIn
      ? builtIn.title
      : (selectedOpt?.dataset?.legacyTitle || `角色${idx + 1}`);
    const handle = builtIn
      ? (row.dataset.resolvedHandle || builtIn.defaultHandle)
      : (row.dataset.resolvedHandle || selectedOpt?.dataset?.legacyHandle || `role${idx + 1}`);
    const agentId = row.querySelector('[data-slot-agent]')?.value || '';
    const modelOverride = row.querySelector('[data-slot-model]')?.value || '';
    const rolePrompt = row.querySelector('[data-slot-prompt]')?.value?.trim() || (builtIn?.defaultPrompt || '');
    const isModerator = String(idx) === String(checkedMod);
    return { roleKey, roleTitle, handle, agentId, modelOverride, rolePrompt, isModerator };
  });
}

function appendRoleSlotTo(container, prefix, options = {}) {
  const current = collectRoleSlotsFrom(container, prefix);
  const usable = getExecutableAgents();
  const nextAgent = usable[current.length % Math.max(1, usable.length)];
  const nextRole = pickNextBuiltInRoleForAppend(current);
  current.push({
    roleKey: nextRole.key,
    roleTitle: nextRole.title,
    handle: nextRole.defaultHandle,
    agentId: nextAgent?.id || '',
    modelOverride: '',
    rolePrompt: nextRole.defaultPrompt,
    isModerator: current.length === 0
  });
  renderRoleSlotsInto(container, prefix, current, options);
}

function refreshRoleSlotsMeta(container, prefix) {
  const rows = [...container.querySelectorAll(`.team-role-slot[data-slot-prefix="${prefix}"]`)];
  const entries = rows.map((row, idx) => {
    const roleSel = row.querySelector('[data-slot-role]');
    const roleVal = roleSel?.value || '';
    const builtIn = roleVal && roleVal !== '__legacy__' ? findBuiltInRoleByKey(roleVal) : null;
    const selectedOpt = roleSel?.options?.[roleSel.selectedIndex];
    return {
      row,
      builtIn,
      legacyHandle: cleanSlotHandleBase(selectedOpt?.dataset?.legacyHandle, `role${idx + 1}`)
    };
  });
  const handles = computeAssignedHandles(entries);
  entries.forEach((entry, idx) => {
    const handle = handles[idx];
    entry.row.dataset.resolvedHandle = handle;
    const badge = entry.row.querySelector('[data-slot-handle-badge]');
    if (badge) badge.textContent = `@${handle}`;
    const promptInput = entry.row.querySelector('[data-slot-prompt]');
    const resetBtn = entry.row.querySelector('[data-slot-prompt-reset]');
    const trimmed = promptInput?.value?.trim() || '';
    const isCustom = entry.builtIn ? (trimmed !== entry.builtIn.defaultPrompt) : (trimmed.length > 0);
    entry.row.dataset.slotPromptCustom = isCustom ? '1' : '0';
    if (resetBtn) resetBtn.hidden = !(entry.builtIn && isCustom);
  });
}

function bindRoleSlotContainer(container, prefix, options = {}) {
  if (!container) return;
  const markDirtyIfTeam = () => {
    if (prefix === 'team') setTeamEditorDirty(true);
  };
  container.addEventListener('input', (e) => {
    markDirtyIfTeam();
    const promptInput = e.target.closest('[data-slot-prompt]');
    if (!promptInput) return;
    const slot = promptInput.closest('.team-role-slot');
    if (!slot) return;
    const roleVal = slot.querySelector('[data-slot-role]')?.value || '';
    const builtIn = roleVal && roleVal !== '__legacy__' ? findBuiltInRoleByKey(roleVal) : null;
    const trimmed = promptInput.value.trim();
    const isCustom = builtIn ? (trimmed !== builtIn.defaultPrompt) : (trimmed.length > 0);
    slot.dataset.slotPromptCustom = isCustom ? '1' : '0';
    const resetBtn = slot.querySelector('[data-slot-prompt-reset]');
    if (resetBtn) resetBtn.hidden = !(builtIn && isCustom);
  });
  container.addEventListener('change', (e) => {
    markDirtyIfTeam();
    const roleSel = e.target.closest('[data-slot-role]');
    if (roleSel) {
      const slot = roleSel.closest('.team-role-slot');
      const builtIn = roleSel.value !== '__legacy__' ? findBuiltInRoleByKey(roleSel.value) : null;
      const promptInput = slot?.querySelector('[data-slot-prompt]');
      if (slot && builtIn && promptInput) {
        if (slot.dataset.slotPromptCustom !== '1' || !promptInput.value.trim()) {
          promptInput.value = builtIn.defaultPrompt;
          slot.dataset.slotPromptCustom = '0';
        }
      }
      refreshRoleSlotsMeta(container, prefix);
      return;
    }
    const agentSel = e.target.closest('[data-slot-agent]');
    if (!agentSel) return;
    const slot = agentSel.closest('.team-role-slot');
    const modelSel = slot?.querySelector('[data-slot-model]');
    if (!modelSel) return;
    const ag = state.agents.find((a) => a.id === agentSel.value) || null;
    const { html } = buildAgentModelOptionsHtml(ag, '', false, '跟随智能体默认');
    modelSel.innerHTML = html;
    syncCustomSelect(modelSel);
  });
  container.addEventListener('click', (e) => {
    const resetPromptBtn = e.target.closest('[data-slot-prompt-reset]');
    if (resetPromptBtn) {
      const slot = resetPromptBtn.closest('.team-role-slot');
      const roleVal = slot?.querySelector('[data-slot-role]')?.value || '';
      const builtIn = roleVal && roleVal !== '__legacy__' ? findBuiltInRoleByKey(roleVal) : null;
      const promptInput = slot?.querySelector('[data-slot-prompt]');
      if (slot && builtIn && promptInput) {
        promptInput.value = builtIn.defaultPrompt;
        slot.dataset.slotPromptCustom = '0';
        resetPromptBtn.hidden = true;
        markDirtyIfTeam();
      }
      return;
    }
    const upBtn = e.target.closest('[data-slot-up]');
    if (upBtn) {
      const idx = Number(upBtn.dataset.slotUp);
      const current = collectRoleSlotsFrom(container, prefix);
      if (idx > 0 && idx < current.length) {
        [current[idx - 1], current[idx]] = [current[idx], current[idx - 1]];
        markDirtyIfTeam();
        renderRoleSlotsInto(container, prefix, current, options);
      }
      return;
    }
    const downBtn = e.target.closest('[data-slot-down]');
    if (downBtn) {
      const idx = Number(downBtn.dataset.slotDown);
      const current = collectRoleSlotsFrom(container, prefix);
      if (idx >= 0 && idx < current.length - 1) {
        [current[idx], current[idx + 1]] = [current[idx + 1], current[idx]];
        markDirtyIfTeam();
        renderRoleSlotsInto(container, prefix, current, options);
      }
      return;
    }
    const delBtn = e.target.closest('[data-slot-del]');
    if (!delBtn) return;
    const current = collectRoleSlotsFrom(container, prefix);
    if (current.length <= 1) {
      showToast('团队至少需保留 1 个角色', 'error');
      return;
    }
    const idx = Number(delBtn.dataset.slotDel);
    current.splice(idx, 1);
    markDirtyIfTeam();
    renderRoleSlotsInto(container, prefix, current, options);
  });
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
      const res = await api(`/api/conversations/${id}/git/pr`, {
        method: 'POST', body: JSON.stringify({ title, body: text })
      });
      showToast(`PR 已创建: ${res.url}`);
    } else {
      const format = $('summaryFormatSelect').value;
      const title = format === 'pr' ? 'PR 描述汇总' : format === 'commit' ? 'Commit 提交信息' : '群聊复盘总结';
      await api(`/api/conversations/${id}/system-message`, {
        method: 'POST', body: JSON.stringify({ title, content: text.trim() })
      });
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

function openSettingsModal(initialTab = 'general', highlightAgentId = null) {
  if (state.agents.some(a => a.id === highlightAgentId && a.driver === 'OpenAiCompatible')) initialTab = 'relays';
  const s = state.settings;
  if (!$('modalSettings').hidden) {
    switchSettingsTab(initialTab);
    return;
  }
  if (state.updateState) renderUpdateState(state.updateState);
  else api('/api/update/status').then(renderUpdateState).catch(() => {});
  state.dirtyAgentIds.clear();
  document.querySelectorAll('input[name="settingCloseAction"]').forEach((r) => { r.checked = r.value === (s.closeAction || 'ask'); });
  document.querySelectorAll('input[name="settingPermPolicy"]').forEach((r) => { r.checked = r.value === (s.permissionPolicy || 'auto'); });
  $('settingTranslateThinking').checked = s.autoTranslateThinking !== false;
  thinkingTrace.populateModels($('settingTranslationModel'));
  $('settingNotifyComplete').checked = s.notifyOnTurnComplete !== false;
  $('settingShowTrayTip').checked = s.showTrayNotifications !== false;
  if ($('settingStartupView')) {
    $('settingStartupView').value = s.startupView || 'new';
    syncCustomSelect($('settingStartupView'));
  }
  $('settingDefaultWorkspace').value = s.defaultWorkspace || '';
  $('settingAutoInjectRules').checked = s.autoInjectProjectRules !== false;
  $('settingAccentGlow').checked = s.accentGlow !== false;
  $('settingCompactMessages').checked = !!s.compactMessages;
  $('settingSendOnEnter').checked = s.sendOnEnter !== false;
  if ($('settingUpdateCheckInterval')) {
    $('settingUpdateCheckInterval').value = String(s.updateCheckIntervalSeconds ?? 3600);
  }
  const prefs = getVisualPrefs();
  document.querySelectorAll('#settingVisualTheme [data-visual-theme]').forEach((b) => {
    b.classList.toggle('active', b.dataset.visualTheme === prefs.theme);
  });
  document.querySelectorAll('#settingParticleDensity [data-particle-density]').forEach((b) => {
    b.classList.toggle('active', Number(b.dataset.particleDensity) === prefs.density);
  });
  $('settingDefaultMode').value = s.defaultGroupMode || 'mention';
  syncCustomSelect($('settingDefaultMode'));
  setHopLimitSelectValue($('settingDefaultHops'), s.defaultMaxAutoHops ?? 3);
  if ($('settingMaxReworkLoops')) {
    $('settingMaxReworkLoops').value = String(s.maxReworkLoops ?? 2);
    syncCustomSelect($('settingMaxReworkLoops'));
  }
  if ($('settingDefaultStageApproval')) $('settingDefaultStageApproval').checked = !!s.defaultRequireStageApproval;
  $('settingDefaultWorktree').checked = !!s.defaultUseWorktree;
  failoverSettings.render();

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
  document.querySelectorAll('.settings-pane').forEach((p) => p.classList.remove('active'));
  const map = {
    general: 'settingsTabGeneral',
    appearance: 'settingsTabAppearance',
    agents: 'settingsTabAgents',
    relays: 'settingsTabRelays',
    failover: 'settingsTabFailover',
    orchestration: 'settingsTabOrchestration',
    about: 'settingsTabAbout'
  };
  $(map[tab] || 'settingsTabGeneral').classList.add('active');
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

function renderAgentManagerList() {
  const isRelay = a => a.driver === 'OpenAiCompatible';
  const relays = state.agents.filter(isRelay);
  renderAgentCards($('agentManagerList'), state.agents.filter(a => !isRelay(a)));
  renderAgentCards($('relayManagerList'), relays, true);
  $('relayEmpty').hidden = relays.length > 0;
  initCustomSelects();
}

function renderAgentCards(host, agents, relay = false) {
  const existing = new Map([...host.children].map(card => [card.dataset.mgrAgent, card]));
  let cursor = host.firstElementChild;
  for (const agent of agents) {
    let card = existing.get(agent.id);
    existing.delete(agent.id);
    if (!card || !state.dirtyAgentIds.has(agent.id)) {
      const template = document.createElement('template');
      template.innerHTML = relay ? relayManagerCardHtml(agent) : agentManagerCardHtml(agent);
      const next = template.content.firstElementChild;
      if (card === cursor && card) cursor = next;
      if (card) card.replaceWith(next);
      card = next;
    }
    if (card !== cursor) host.insertBefore(card, cursor);
    card.hidden = !relay && state.agentFilter === 'installed' && !agent.installed;
    cursor = card.nextElementSibling;
  }
  for (const card of existing.values()) card.remove();
}

function relayManagerCardHtml(a) {
  const id = escapeHtml(a.id);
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
  const protoOpts = PROVIDER_PROTOCOLS.map((p) =>
    `<option value="${escapeHtml(p.id)}" ${p.id === proto ? 'selected' : ''}>${escapeHtml(p.label)}</option>`
  ).join('');
  const compatNames = getCompatibleCliNamesForProtocol(proto);
  const compatHtml = compatNames.length
    ? compatNames.map((n) => `<span class="provider-compat-pill">${escapeHtml(n)}</span>`).join('')
    : '<span class="rc-desc">暂无兼容 CLI</span>';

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
    <div class="provider-compat-row" data-mgr-compat="${id}"><span class="rc-desc" style="font-size:11px;">可借用 CLI:</span>${compatHtml}</div>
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
      <button class="btn btn-secondary btn-xs ${state.dirtyAgentIds.has(id) ? 'agent-save-dirty' : ''}" data-mgr-save="${id}" type="button">${state.dirtyAgentIds.has(id) ? '保存配置 *' : '保存配置'}</button>
      <button class="btn btn-ghost btn-xs" data-mgr-refresh-models="${id}" type="button">🔄 拉取模型</button>
      <button class="btn btn-ghost btn-xs" data-mgr-test-relay="${id}" type="button">⚡ 测试连接</button>
      <button class="btn btn-danger btn-xs" data-mgr-del="${id}" type="button">删除</button>
    </div>
  </div>`;
}

function agentManagerCardHtml(a) {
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
    return `<div class="agent-mgr-card" data-mgr-agent="${escapeHtml(a.id)}">` +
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
          `<label class="checkbox-row"><input type="checkbox" data-mgr-enabled="${escapeHtml(a.id)}" ${a.enabled ? 'checked' : ''} />启用</label>` +
          (a.isCustom ? `<button class="btn btn-danger btn-xs" data-mgr-del="${escapeHtml(a.id)}" type="button">删除</button>` : '') +
        `</div>` +
      `</div>` +

      `<div class="agent-actions-bar">` +
        (!a.installed && a.installCommand
          ? `<button class="btn btn-primary btn-xs" data-mgr-install="${escapeHtml(a.id)}" title="${escapeHtml(a.installCommand)}" type="button">⬇ 一键安装 CLI</button>`
          : '') +
        (!a.installed && !a.installCommand && a.docsUrl
          ? `<button class="btn btn-secondary btn-xs" data-mgr-docs="${escapeHtml(a.docsUrl)}" type="button">↗ 查看官方安装指南</button>`
          : '') +
        (a.installed && supportsLogin
          ? `<button class="btn btn-secondary btn-xs" data-mgr-login="${escapeHtml(a.id)}" title="${escapeHtml(a.loginHint || '打开原生 CLI 登录，无反代')}" type="button">🔑 原生 CLI 登录</button>`
          : '') +
        (a.installed
          ? `<button class="btn btn-ghost btn-xs" data-mgr-refresh-auth="${escapeHtml(a.id)}" type="button">↻ ${supportsLogin ? '刷新登录态' : '检查凭据配置'}</button>`
          : '') +
        `<button class="btn btn-ghost btn-xs" data-mgr-refresh-models="${escapeHtml(a.id)}" title="${isDeepSeekHarness ? '重新读取 DeepSeek Harness ACP 的供应商和模型' : '重新读取本地配置 / CLI / Base URL 获取可用模型列表'}" type="button">↻ 刷新模型</button>` +
        (a.installed && a.installCommand
          ? `<button class="btn btn-ghost btn-xs" data-mgr-upgrade="${escapeHtml(a.id)}" type="button">↑ 更新版本</button>`
          : '') +
      `</div>` +

      `<div class="grid-2" style="margin-top:8px;">` +
        `<div class="input-with-btn">` +
          `<input class="input-compact" data-mgr-cmd="${escapeHtml(a.id)}" value="${escapeHtml(a.commandPath)}" placeholder="命令路径" />` +
          `<button class="btn btn-secondary btn-xs" data-mgr-pick-cmd="${escapeHtml(a.id)}" title="浏览选择 CLI 可执行文件" type="button">浏览</button>` +
        `</div>` +
        `<div class="agent-model-row">` +
          `<select class="select-full" data-mgr-model-select="${escapeHtml(a.id)}" title="从本 CLI 已发现的模型中选择">${modelOptsHtml}</select>` +
        `</div>` +
      `</div>` +
      `<input class="input-compact" style="margin-top:6px;" data-mgr-model="${escapeHtml(a.id)}" value="${escapeHtml(a.defaultModel || '')}" placeholder="输入自定义模型 ID（如 claude-sonnet-4-5 / deepseek-chat）" ${isCustomSelected ? '' : 'hidden'} />` +

      `<details class="agent-custom-model-box" ${hasOverride || (isDeepSeekHarness && a.authStatus === 'logged_out') ? 'open' : ''}>` +
        `<summary>免登录直连 · 自定义模型 / API Key / 环境变量（零反代直接传给原版 CLI）</summary>` +
        `<div class="agent-override-note">${isDeepSeekHarness ? escapeHtml(a.loginHint || '') : '不登录供应商账号时，填写下方配置保存即可直接以环境变量注入给原生 CLI（若填写了 Base URL 会尝试自动拉取 /models）。'}</div>` +
        `<div class="grid-2">` +
          `<input class="input-compact" data-mgr-baseurl="${escapeHtml(a.id)}" value="${escapeHtml(a.customBaseUrl || '')}" placeholder="${escapeHtml(urlLabel)}" />` +
          `<div class="input-with-btn">` +
            `<input class="input-compact" type="password" data-mgr-apikey="${escapeHtml(a.id)}" value="" placeholder="${escapeHtml(a.hasCustomApiKey ? '已保存，留空保留原密钥' : keyLabel)}" />${a.hasCustomApiKey ? `<label><input type="checkbox" data-mgr-clear-key="${escapeHtml(a.id)}">清除密钥</label>` : ''} ` +
            `<button class="btn btn-ghost btn-xs input-eye-btn" data-mgr-toggle-key="${escapeHtml(a.id)}" title="显示 / 隐藏 API Key" type="button">👁</button>` +
          `</div>` +
        `</div>` +
        `<textarea class="textarea-compact" rows="2" style="margin-top:6px;font-family:var(--font-mono);font-size:11.5px;" data-mgr-env="${escapeHtml(a.id)}" placeholder="每行填写 KEY=VALUE。已保存的变量留空保留原值，删除整行可移除。">${escapeHtml((a.envVarNames || []).map(k => k + '=').join('\n'))}</textarea>` +
      `</details>` +

      `<div style="margin-top:7px;display:flex;justify-content:flex-end;">` +
        `<button class="btn btn-secondary btn-xs ${state.dirtyAgentIds.has(a.id) ? 'agent-save-dirty' : ''}" data-mgr-save="${escapeHtml(a.id)}" type="button">${state.dirtyAgentIds.has(a.id) ? '保存配置 *' : '保存配置'}</button>` +
      `</div>` +
    `</div>`;
}

async function saveAgentCardConfig(id, { reloadAfter = true } = {}) {
  const existing = state.agents.find((a) => a.id === id);
  if (!existing) return;
  const card = document.querySelector(`[data-mgr-agent="${CSS.escape(id)}"]`);
  const cmdEl = card?.querySelector('[data-mgr-cmd]');
  if (!card) return;
  const isRelay = existing.driver === 'OpenAiCompatible';
  const endpoint = card.querySelector('[data-mgr-baseurl]');
  const key = card.querySelector('[data-mgr-apikey]');
  if (isRelay && !endpoint.reportValidity()) throw new Error('请输入有效的 API 端点地址。');
  if (isRelay && endpoint.value.trim() !== existing.customBaseUrl && existing.hasCustomApiKey && !key.value.trim() && !card.querySelector('[data-mgr-clear-key]')?.checked) {
    key.focus();
    throw new Error('更改端点时，请填写新端点的 API Key，或勾选清除密钥。');
  }
  const readFields = () => ({
      name: isRelay ? (card.querySelector('[data-mgr-name]')?.value.trim() || existing.name) : existing.name,
      handle: isRelay ? (card.querySelector('[data-mgr-handle]')?.value.trim().replace(/^@/, '') || existing.handle) : existing.handle,
      driver: existing.driver,
      protocol: isRelay ? (card.querySelector('[data-mgr-protocol]')?.value || existing.protocol || 'openai-completions') : null,
      commandPath: cmdEl?.value.trim() || '',
      defaultModel: card.querySelector('[data-mgr-model]').value.trim(),
      enabled: card.querySelector('[data-mgr-enabled]').checked,
      customBaseUrl: card.querySelector('[data-mgr-baseurl]').value.trim(),
      customApiKey: card.querySelector('[data-mgr-clear-key]')?.checked ? '' : (card.querySelector('[data-mgr-apikey]').value.trim() || null),
      envVars: isRelay ? null : parseEnvLines(card.querySelector('[data-mgr-env]').value)
  });
  const body = JSON.stringify(readFields());
  const updated = await api(`/api/agents/${encodeURIComponent(id)}`, { method: 'PUT', body });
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

async function saveSettingsFromModal() {
  if (state.dirtyAgentIds.size > 0) {
    const dirtyList = [...state.dirtyAgentIds];
    for (const id of dirtyList) {
      await saveAgentCardConfig(id, { reloadAfter: false });
    }
    await loadAgents();
    if (state.detail) renderActiveConversation();
  }

  const closeAction = document.querySelector('input[name="settingCloseAction"]:checked')?.value || 'ask';
  const permissionPolicy = document.querySelector('input[name="settingPermPolicy"]:checked')?.value || 'auto';
  const nextDefaultWs = $('settingDefaultWorkspace').value.trim();
  const rawUpdInterval = Number($('settingUpdateCheckInterval')?.value ?? state.settings.updateCheckIntervalSeconds ?? 3600);
  const updateCheckIntervalSeconds = (!Number.isFinite(rawUpdInterval) || rawUpdInterval <= 0)
    ? 0
    : Math.max(5, Math.min(604800, Math.floor(rawUpdInterval)));
  const translationSettings = thinkingTrace.readSettings();
  const translationChanged = Object.entries(translationSettings).some(([key, value]) => value !== state.settings[key]);
  const payload = {
    ...state.settings,
    ...translationSettings,
    closeAction,
    permissionPolicy,
    startupView: $('settingStartupView')?.value || 'new',
    notifyOnTurnComplete: $('settingNotifyComplete').checked,
    showTrayNotifications: $('settingShowTrayTip').checked,
    defaultWorkspace: nextDefaultWs,
    autoInjectProjectRules: $('settingAutoInjectRules').checked,
    accentGlow: $('settingAccentGlow').checked,
    compactMessages: $('settingCompactMessages').checked,
    sendOnEnter: $('settingSendOnEnter').checked,
    defaultGroupMode: $('settingDefaultMode').value,
    defaultMaxAutoHops: Number($('settingDefaultHops').value),
    maxReworkLoops: Number($('settingMaxReworkLoops')?.value ?? 2),
    defaultRequireStageApproval: !!$('settingDefaultStageApproval')?.checked,
    agentFailover: failoverSettings.read(),
    defaultUseWorktree: $('settingDefaultWorktree').checked,
    updateCheckIntervalSeconds,
    quickChatAgentIds: state.settings.quickChatAgentIds || []
  };

  state.settings = await api('/api/settings', { method: 'PUT', body: JSON.stringify(payload) });
  if (translationChanged) thinkingTrace.settingsChanged();
  scheduleAutoUpdateCheck({ immediateInitial: false });
  if (nextDefaultWs) state.heroWorkspace = nextDefaultWs;
  state.heroMode = state.settings.defaultGroupMode || 'mention';
  applyAppearanceSettings();
  if (!$('heroView').hidden) renderHeroState();
  else if (state.draftRoom) renderDraftRoom();
  else if (state.detail) renderActiveConversation();
  if (state.dirtyAgentIds.size) { showToast('保存期间有新的编辑，请再次保存'); return; }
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
    state.settings = await api('/api/settings', { method: 'PUT', body: JSON.stringify({ ...state.settings, autoInjectProjectRules: wantInject }) });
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
    $('promptRecipesList').innerHTML = '<div class="rc-desc" style="padding:12px 0;">暂无匹配的 Prompt 配方，可在下方新建。</div>';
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
    await api('/api/prompts', {
      method: 'POST',
      body: JSON.stringify({ title, category, content })
    });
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
  const res = await api('/api/library/import', { method: 'POST', body: JSON.stringify(parsed) });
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
  await api('/api/presets', {
    method: 'POST',
    body: JSON.stringify({
      name,
      description: `${roles.length} 位成员 · ${MODE_LABELS[$('createGroupMode').value] || '自定义'}`,
      groupMode: $('createGroupMode').value,
      maxAutoHops: Number($('createMaxHops').value),
      requireStageApproval: !!$('createStageApproval')?.checked,
      useWorktree: $('createUseWorktree').checked,
      roles
    })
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
    const created = await api('/api/presets', {
      method: 'POST',
      body: JSON.stringify(payload)
    });
    await loadPresets();
    const newTeam = state.presets.find((x) => x.id === created?.id) || created;
    if (newTeam) {
      loadTeamIntoEditor(newTeam, false);
      scrollTeamCardIntoView(newTeam.id, { flash: true });
      const nameEl = $('teamEditName');
      if (nameEl) {
        nameEl.focus();
        nameEl.select();
      }
      showToast(`已复制为新团队「${newTeam.name}」，可直接重命名或调整配置`);
    }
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
  await loadPresets();
  if (selectTeamId) {
    const team = state.presets.find((t) => t.id === selectTeamId);
    if (team) loadTeamIntoEditor(team, false);
    else resetTeamEditor();
  } else if (state.presets.length > 0) {
    loadTeamIntoEditor(state.presets[0], false);
  } else {
    resetTeamEditor();
  }
  renderTeamsManagerList();
  $('modalTeams').hidden = false;
  if (state.editingTeamId) scrollTeamCardIntoView(state.editingTeamId);
  syncTeamEditorStateUI();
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
  const total = state.presets ? state.presets.length : 0;
  if (countEl) {
    countEl.textContent = `${total}`;
    countEl.hidden = total === 0;
  }
  if (!listEl) return;
  if (!state.presets || state.presets.length === 0) {
    listEl.innerHTML = '<div class="rc-desc" style="padding:10px 0;">暂无团队，可在右侧新建。</div>';
    return;
  }
  listEl.innerHTML = state.presets.map((t) => {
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

function resetTeamEditor() {
  state.editingTeamId = null;
  $('teamEditName').value = '';
  $('teamEditDesc').value = '';
  $('teamEditMode').value = state.settings.defaultGroupMode || 'mention';
  $('teamEditWorktree').checked = !!state.settings.defaultUseWorktree;
  if ($('teamEditStageApproval')) $('teamEditStageApproval').checked = !!state.settings.defaultRequireStageApproval;
  syncCustomSelect($('teamEditMode'));
  setHopLimitSelectValue($('teamEditHops'), state.settings.defaultMaxAutoHops ?? 3);
  renderTeamMembersEditor([]);
  setTeamEditorDirty(false);
  const scrollEl = $('teamEditorScroll');
  if (scrollEl) scrollEl.scrollTop = 0;
}

function loadTeamIntoEditor(team, cloneAsNew = false) {
  state.editingTeamId = cloneAsNew ? null : team.id;
  $('teamEditName').value = cloneAsNew ? `${team.name} (副本)` : team.name;
  $('teamEditDesc').value = team.description || '';
  $('teamEditMode').value = team.groupMode || 'mention';
  $('teamEditWorktree').checked = !!team.useWorktree;
  if ($('teamEditStageApproval')) $('teamEditStageApproval').checked = !!team.requireStageApproval;
  syncCustomSelect($('teamEditMode'));
  setHopLimitSelectValue($('teamEditHops'), team.maxAutoHops ?? 3);
  renderTeamMembersEditor(team.roles || []);
  setTeamEditorDirty(!!cloneAsNew);
  if (cloneAsNew && $('btnSaveTeam')) $('btnSaveTeam').textContent = '另存为新团队';
  const scrollEl = $('teamEditorScroll');
  if (scrollEl) scrollEl.scrollTop = 0;
  renderTeamsManagerList();
}

async function saveTeamFromEditor() {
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

  let saved;
  if (state.editingTeamId) {
    saved = await api(`/api/presets/${encodeURIComponent(state.editingTeamId)}`, {
      method: 'PUT',
      body: JSON.stringify(payload)
    });
  } else {
    saved = await api('/api/presets', {
      method: 'POST',
      body: JSON.stringify(payload)
    });
  }

  await loadPresets();
  if (saved?.id) state.editingTeamId = saved.id;
  setTeamEditorDirty(false);
  renderTeamsManagerList();
  if (saved?.id) scrollTeamCardIntoView(saved.id);
  showToast(`团队「${name}」已保存`);
}

function resolveUniqueHandle(usedHandles, desired, fallback) {
  const clean = String(desired || '').trim().replace(/^@+/, '').replace(/[^a-zA-Z0-9_\-\u4e00-\u9fa5]/g, '') || fallback || 'agent';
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
  const usable = getExecutableAgents();
  if (usable.length === 0) {
    showToast('当前没有已安装并启用的本地智能体，请先在设置中安装或启用 CLI', 'error');
    openSettingsModal('agents');
    return;
  }

  if (state.eventSource) {
    state.eventSource.close();
    state.eventSource = null;
  }
  state.activeId = null;
  state.detail = null;
  state.isRunning = false;
  state.userCollapsedDrawerInGroup = false;

  const usedHandles = new Set();
  const members = (team.roles || []).map((r, idx) => {
    const ag = r.agentId
      ? state.agents.find((a) => a.id === r.agentId)
      : usable[idx % usable.length];
    const agentId = r.agentId || ag.id;
    const effHandle = resolveUniqueHandle(usedHandles, r.handle, ag?.handle || agentId);
    return {
      id: `draft_${idx}`,
      agentId,
      roleKey: r.roleKey || resolveBuiltInRole(r)?.key || '',
      displayName: r.roleTitle || '',
      memberHandle: effHandle,
      effectiveName: r.roleTitle || ag?.name || agentId,
      effectiveHandle: effHandle,
      rolePrompt: r.rolePrompt || '',
      isModerator: !!r.isModerator,
      modelOverride: r.modelOverride || '',
      agentName: ag?.name || agentId,
      agentHandle: ag?.handle || agentId,
      agentColor: ag?.color || '#6366F1',
      agentDefaultModel: ag?.defaultModel || '',
      agentCliDefaultModel: ag?.cliDefaultModel || '',
      agentAuthStatus: ag?.authStatus || 'unknown'
    };
  });

  leaveSelection(crypto.randomUUID());
  state.draftRoom = {
    kind: 'group',
    teamId: team.id,
    teamName: team.name,
    customized: false,
    title: team.name,
    titleCustomized: false,
    description: team.description || '',
    groupMode: team.groupMode || 'mention',
    maxAutoHops: team.maxAutoHops ?? 3,
    requireStageApproval: !!team.requireStageApproval,
    workspacePath: preferredWorkspace
      ? String(preferredWorkspace).trim()
      : (fromHero
        ? (state.heroWorkspace || state.settings.defaultWorkspace)
        : (currentWorkspacePath() || state.heroWorkspace || state.settings.defaultWorkspace)),
    useWorktree: !!team.useWorktree,
    members
  };

  $('modalTeams').hidden = true;
  renderConversationLists();
  renderDraftRoom();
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
  const res = await api('/api/git/worktrees/cleanup', {
    method: 'POST',
    body: JSON.stringify({ workspacePath: ws, worktreePath: wtPath, branchName, deleteBranch: true })
  });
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
  const res = await api('/api/git/worktrees/prune-orphans', {
    method: 'POST',
    body: JSON.stringify({ workspacePath: ws, deleteMergedBranches: true, candidates })
  });
  showToast(`已清理 ${res.removedCount} 个工作树。${(res.logs || []).join(" · ")}`);
  if (!$('modalWorktrees').hidden && currentWorkspacePath() === ws) await openWorktreesModal();
}

let searchRequest = 0;
function openSearchModal() {
  ++searchRequest;
  const projects = $('searchProject');
  const previous = projects.value;
  projects.replaceChildren(new Option('所有项目', ''), ...getKnownWorkspaces().map(ws => new Option(basename(ws), ws)));
  projects.value = previous;
  if (projects.selectedIndex < 0) projects.selectedIndex = 0;
  syncCustomSelect(projects);
  projects.onchange = runGlobalSearch;
  $('searchRole').oninput = runGlobalSearch;
  $('modalSearch').hidden = false;
  $('globalSearchInput').focus();
  $('globalSearchInput').select();
}

async function runGlobalSearch() {
  const request = ++searchRequest;
  const q = $('globalSearchInput').value.trim();
  if (!q) {
    $('globalSearchResults').innerHTML = '<div class="rc-desc">请输入搜索关键词。</div>';
    return;
  }
  const stillCurrent = () => request === searchRequest && !$('modalSearch').hidden && q === $('globalSearchInput').value.trim();
  const results = $('globalSearchResults');
  results.textContent = '正在搜索…';
  let hits;
  try {
    const params = new URLSearchParams({q, limit:50, project:$('searchProject').value, role:$('searchRole').value});
    hits = await api(`/api/search?${params}`);
  } catch (error) {
    if (stillCurrent()) results.textContent = '搜索失败，请重试。';
    return;
  }
  if (!stillCurrent()) return;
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
  $('modalSearch').hidden = true;
  if (state.activeId !== convId) {
    await selectConversation(convId);
  }
  if (state.activeId !== convId) return;
  if (!findMsg(Number(msgId))) await loadMessagePage('before', Number(msgId) + 1);
  setTimeout(() => {
    if (state.activeId !== convId) return;
    const el = document.querySelector(`[data-msg-id="${msgId}"]`);
    if (el) {
      el.scrollIntoView({ behavior: 'smooth', block: 'center' });
      el.classList.remove('msg-highlight');
      void el.offsetWidth;
      el.classList.add('msg-highlight');
    }
  }, 120);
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
    targetTab = {
      id: canonicalId,
      kind: 'file',
      title: basename(decodeDisplayPath(cleanTarget || cleanRaw)) || cleanRaw,
      badge: meta.badgeText,
      badgeCls: meta.badgeClass,
      rawPath: cleanRaw,
      fullPath: '',
      inspectData: null,
      viewMode: 'rendered',
      imageZoom: 'fit',
      dirFilter: '',
    };
    const activeTab = getActiveWorkbenchTab();
    if (activeTab && activeTab.kind === 'newtab') {
      const idx = workbench.tabs.indexOf(activeTab);
      workbench.tabs[idx] = targetTab;
    } else {
      workbench.tabs.push(targetTab);
    }
  }

  if (!hasStoredDrawerWidth() && getCurrentDrawerWidth() < 460) {
    applyPaneWidths(undefined, clampDrawerWidth(Math.min(540, Math.round(window.innerWidth * 0.44))), { persist: false });
  }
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
    targetTab = {
      id: `inline:${num}`,
      kind: 'file',
      isInlineSnippet: true,
      title: label,
      badge: isSvg ? 'SVG' : '</>',
      badgeCls: isSvg ? 'b-svg' : 'b-html',
      rawPath: '',
      fullPath: '',
      inspectData,
      viewMode: 'rendered',
      imageZoom: 'fit',
      dirFilter: '',
    };
    const activeTab = getActiveWorkbenchTab();
    if (activeTab && activeTab.kind === 'newtab') {
      const idx = workbench.tabs.indexOf(activeTab);
      workbench.tabs[idx] = targetTab;
    } else {
      workbench.tabs.push(targetTab);
    }
  }

  if (!hasStoredDrawerWidth() && getCurrentDrawerWidth() < 460) {
    applyPaneWidths(undefined, clampDrawerWidth(Math.min(560, Math.round(window.innerWidth * 0.46))), { persist: false });
  }
  activateWorkbenchTab(targetTab.id, { ensureOpen: true });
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
    const res = await api('/api/system/open-external', {
      method: 'POST',
      body: JSON.stringify({
        path: target,
        workspacePath: ws || null,
        mode,
        tool: opts.tool || null,
        line: opts.line || null
      })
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
    if (!state.conversations.some(item => item.conversation.id === recipient))
      state.conversations.unshift({ conversation: detail.conversation, members: detail.members || [] });
    if (selectionVersion === version && composerDraft() === origin)
      await selectConversation(recipient, true, detail);
    else renderConversationLists();
    if (composerKey !== sourceKey && drafts.get(sourceKey) === origin) drafts.delete(sourceKey);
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
        dto = await api(`/api/teams/${encodeURIComponent(draft.teamId)}/launch`, {
          method: 'POST',
          body: JSON.stringify({
            workspacePath: draft.workspacePath || state.heroWorkspace || state.settings.defaultWorkspace,
            title: cleanTitle,
            useWorktree: draft.useWorktree
          })
        });
      } else {
        dto = await api('/api/conversations', {
          method: 'POST',
          body: JSON.stringify({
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
          })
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

      const dto = await api('/api/conversations', {
        method: 'POST',
        body: JSON.stringify({
          title: cleanTitle,
          kind: 'direct',
          groupMode: 'mention',
          maxAutoHops: 1,
          workspacePath: state.heroWorkspace || state.settings.defaultWorkspace,
          useWorktree: !!state.heroUseWorktree,
          members: [{ agentId: pickedAgent.id, rolePrompt: '', isModerator: false, modelOverride, reasoningEffortOverride: effortOverride }]
        })
      });
      await attachCreated(dto);
    }

    const res = await api(`/api/conversations/${recipient}/messages`, {
      method: 'POST',
      body: JSON.stringify({ content: effectiveText, filePaths, attachments, mode: sendMode, recipientMemberId })
    });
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
    const nav = e.target.closest('.conv-item-main, .team-quick-item');
    if (nav && (e.key === 'Enter' || e.key === ' ')) { e.preventDefault(); nav.click(); }
  });
}

function bindEvents() {
  agentSwitch.bind();
  thinkingTrace.bind($('timeline'));
  initCustomSelects();
  initTooltips();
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

  $('btnWinMin').onclick = () => api('/api/system/window/minimize', { method: 'POST' });
  $('btnWinMax').onclick = async () => {
    const res = await api('/api/system/window/toggle-maximize', { method: 'POST' });
    if (res?.supported) window.__chorusWindowState?.(!!res.maximized);
  };
  $('btnWinClose').onclick = () => api('/api/system/window/close', { method: 'POST' });

  $('btnToggleSidebar').onclick = () => {
    $('appShell').classList.add('sidebar-collapsed');
    $('btnExpandSidebar').hidden = false;
    $('btnExpandSidebar').focus();
  };
  $('btnExpandSidebar').onclick = () => {
    $('appShell').classList.remove('sidebar-collapsed');
    $('btnExpandSidebar').hidden = true;
    $('btnToggleSidebar').focus();
  };
  $('btnNavBack').onclick = () => {
    if (state.historyIdx > 0) {
      state.historyIdx--;
      updateHistoryButtons();
      selectConversation(state.history[state.historyIdx], false);
    }
  };
  $('btnNavForward').onclick = () => {
    if (state.historyIdx < state.history.length - 1) {
      state.historyIdx++;
      updateHistoryButtons();
      selectConversation(state.history[state.historyIdx], false);
    }
  };

  $('convSearchInput').addEventListener('input', (e) => {
    state.searchQuery = e.target.value;
    renderConversationLists();
  });

  // Reasoning effort adaptive slider popover
  document.querySelectorAll('[data-open-effort]').forEach((btn, idx) => {
    btn.dataset.anchorKey = `effort_${idx}`;
    btn.onclick = (e) => {
      e.stopPropagation();
      openEffortPopover(btn);
    };
  });

  // Permission mode quick popover
  document.querySelectorAll('[data-toggle-perm]').forEach((btn, idx) => {
    btn.dataset.anchorKey = `perm_${idx}`;
    btn.onclick = (e) => {
      e.stopPropagation();
      openPermPopover(btn);
    };
  });

  // Folder pickers
  const pickFolder = async (onPicked) => {
    const res = await api('/api/system/pick-folder', { method: 'POST' });
    if (res?.path) await onPicked(res.path);
    else if (res && res.supported === false) showToast('当前为浏览器模式，请在设置中手动输入目录路径', 'error');
  };

  const setDefaultWorkspaceOnly = async (path) => {
    collapsedWorkspaces.delete(String(path || '').trim().toLowerCase());
    saveCollapsedWorkspaces();
    state.heroWorkspace = path;
    state.settings.defaultWorkspace = path;
    await recordWorkspaceLocallyAndSave(path);
    renderConversationLists();
    if (!$('heroView').hidden) {
      renderHeroState();
    } else {
      updateWorkspaceBreadcrumb();
    }
    showToast(`默认工作目录已设为 ${basename(path)}（不影响已有会话与草稿）`);
  };

  $('btnPickDefaultWs').onclick = () => pickFolder(setDefaultWorkspaceOnly);
  $('btnWorkspaceBreadcrumb').onclick = (e) => {
    e.stopPropagation();
    const scope = state.draftRoom ? 'draft' : (state.activeId ? 'active' : 'hero');
    openWorkspacePopover($('btnWorkspaceBreadcrumb'), scope);
  };
  if ($('btnHeroWs')) {
    $('btnHeroWs').onclick = (e) => {
      e.stopPropagation();
      openWorkspacePopover($('btnHeroWs'), 'hero');
    };
  }
  if ($('groupBannerWsBtn')) {
    $('groupBannerWsBtn').onclick = (e) => {
      e.stopPropagation();
      openWorkspacePopover($('groupBannerWsBtn'), state.draftRoom ? 'draft' : 'active');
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
      if (!await writeRoomPart('conversation', '', { method: 'PATCH', body: JSON.stringify({ requireStageApproval: next }) })) return;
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
      const known = getKnownWorkspaces();
      const allCol = cats.every((c) => !!c.collapsed) &&
        known.every((w) => collapsedWorkspaces.has(w.toLowerCase()));
      if (allCol) {
        collapsedWorkspaces.clear();
        cats.forEach((c) => { c.collapsed = false; });
      } else {
        known.forEach((w) => collapsedWorkspaces.add(w.toLowerCase()));
        cats.forEach((c) => { c.collapsed = true; });
      }
      saveCollapsedWorkspaces();
      const savePromise = persistWorkspaceCategories(cats);
      renderConversationLists();
      await savePromise;
    };
  }
  if ($('btnSidebarNewDirect')) {
    $('btnSidebarNewDirect').onclick = () => openDirectDraftRoom();
  }
  $('btnPickCreateWs').onclick = () => pickFolder((p) => { $('createWorkspace').value = p; });
  $('btnPickSettingsWs').onclick = () => pickFolder((p) => { $('settingDefaultWorkspace').value = p; });

  const pickFile = async (onPicked) => {
    const res = await api('/api/system/pick-file', { method: 'POST' });
    if (res?.path) await onPicked(res.path);
    else if (res && res.supported === false) showToast('当前为浏览器模式，请手动输入可执行文件路径', 'error');
  };
  if ($('btnPickCustomCmd')) {
    $('btnPickCustomCmd').onclick = () => pickFile((p) => { $('customCmd').value = p; });
  }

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
    const res = await api('/api/system/open-in-ide', {
      method: 'POST',
      body: JSON.stringify({ path: currentWorkspacePath(), tool: item.dataset.ideTool })
    });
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
          agentId: newAg.id,
          displayName: '',
          memberHandle: newAg.handle,
          effectiveName: newAg.name,
          effectiveHandle: newAg.handle,
          modelOverride: newAg.defaultModel || '',
          agentName: newAg.name,
          agentHandle: newAg.handle,
          agentColor: newAg.color || '#6366F1',
          agentDefaultModel: newAg.defaultModel || '',
          agentCliDefaultModel: newAg.cliDefaultModel || '',
          agentAuthStatus: newAg.authStatus || 'unknown'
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
      if (!await writeRoomPart('members', `/members/${m.id}`, {
        method: 'PATCH',
        body: JSON.stringify({ modelOverride: nextModel })
      })) return;
      showToast(`${m.agentName} 模型已切换为 ${nextModel || '默认模型'}`);
    };
  }
  const bindAuthStripClicks = (stripEl) => {
    if (!stripEl) return;
    stripEl.onclick = async (e) => {
      const loginBtn = e.target.closest('[data-quick-login]');
      if (loginBtn) {
        const res = await api(`/api/agents/${encodeURIComponent(loginBtn.dataset.quickLogin)}/login`, { method: 'POST' });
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
    $('teamQuickList').addEventListener('keydown', (e) => {
      if (isImeKey(e)) return;
      if (e.key !== 'Enter' && e.key !== ' ') return;
      const item = e.target.closest('[data-launch-team]');
      if (item) { e.preventDefault(); openTeamDraftRoom(item.dataset.launchTeam); }
    });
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
    editorPane.addEventListener('input', onTeamFieldDirty);
    editorPane.addEventListener('change', onTeamFieldDirty);
  }
  if ($('btnNewTeamForm')) {
    $('btnNewTeamForm').onclick = async () => {
      if (!(await confirmDiscardTeamEdits())) return;
      resetTeamEditor();
      renderTeamsManagerList();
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
      renderTeamsManagerList();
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
        const restored = await api(`/api/presets/${encodeURIComponent(id)}/reset`, { method: 'POST' });
        await loadPresets();
        if (restored) loadTeamIntoEditor(restored, false);
        renderTeamsManagerList();
        showToast('已恢复该内置团队的默认配置');
        return;
      }
      const delBtn = e.target.closest('[data-team-del]');
      if (delBtn) {
        e.stopPropagation();
        const id = delBtn.dataset.teamDel;
        await api(`/api/presets/${encodeURIComponent(id)}`, { method: 'DELETE' });
        await loadPresets();
        if (state.editingTeamId === id) {
          if (state.presets.length > 0) loadTeamIntoEditor(state.presets[0], false);
          else resetTeamEditor();
        }
        renderTeamsManagerList();
        showToast('已删除自定义团队');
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

  $('btnQuickRediscover').onclick = async () => {
    showToast('正在探测本机智能体 CLI…');
    state.agents = await api('/api/agents/discover', { method: 'POST' });
    await loadAgents();
    showToast(`已探测 ${state.agents.filter((a) => a.installed && !isModelProvider(a)).length} 个本机 CLI`);
  };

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
  const closeLightbox = () => {
    if (!$('imageLightbox')) return;
    $('imageLightbox').hidden = true;
    $('imageLightboxImg').removeAttribute('src');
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

  $('btnBrandHome').onclick = clearActiveConversation;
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

  const tryCloseModal = (modalEl) => {
    if (!modalEl || modalEl.hidden) return false;
    if (modalEl.id === 'modalConfirm') {
      resolveConfirmDialog(false);
      return true;
    }
    if (modalEl.id === 'modalTeams' && state.teamEditorDirty) {
      if (!$('modalConfirm').hidden) return true;
      confirmDiscardTeamEdits().then((ok) => {
        if (ok && !modalEl.hidden) {
          state.teamEditorDirty = false;
          modalEl.hidden = true;
        }
      });
      return true;
    }
    if (modalEl.id === 'modalSettings' && state.dirtyAgentIds.size > 0) {
      if (!$('modalConfirm').hidden) return true;
      confirmDiscardAgentEdits().then((ok) => {
        if (ok && !modalEl.hidden) {
          if (state.updateState) renderUpdateState(state.updateState);
  else api('/api/update/status').then(renderUpdateState).catch(() => {});
  state.dirtyAgentIds.clear();
          applyAppearanceSettings();
          modalEl.hidden = true;
        }
      });
      return true;
    }
    if (modalEl.id === 'modalSettings') {
      if (state.updateState) renderUpdateState(state.updateState);
  else api('/api/update/status').then(renderUpdateState).catch(() => {});
  state.dirtyAgentIds.clear();
      applyAppearanceSettings();
    }
    if (modalEl.id === 'modalSummary') cancelSummaryRequest();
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

  // Inline conversation rename (active conversation OR draft room)
  const startInlineRename = (convId, currentTitle, targetEl, isDraftTitle = false) => {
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
  };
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
    await api('/api/system/window/hide-to-tray', { method: 'POST', body: JSON.stringify({ remember }) });
    if (remember) state.settings.closeAction = 'minimize';
  };
  $('btnConfirmQuit').onclick = async () => {
    const remember = $('closeRememberCheckbox').checked;
    $('modalClosePrompt').hidden = true;
    await api('/api/system/window/quit', { method: 'POST', body: JSON.stringify({ remember }) });
  };

  // Settings modal
  document.querySelectorAll('.settings-nav-item').forEach((btn) => {
    btn.onclick = () => switchSettingsTab(btn.dataset.settingsTab);
  });
  $('btnSaveSettings').onclick = saveSettingsFromModal;
  $('btnOpenDataDir').onclick = () => api('/api/system/open-folder', { method: 'POST', body: JSON.stringify({}) });
  if ($('cornerVersionTag')) $('cornerVersionTag').onclick = () => openSettingsModal('about');
  if ($('btnUpdatePill')) $('btnUpdatePill').onclick = () => openSettingsModal('about');
  if ($('btnCheckUpdate')) $('btnCheckUpdate').onclick = () => checkAppUpdates({ silent: false });
  if ($('btnDownloadUpdate')) {
    $('btnDownloadUpdate').onclick = async () => {
      try {
        const snap = await api('/api/update/download', { method: 'POST' });
        renderUpdateState(snap);
        if (snap?.status === 'downloading') pollUpdateDownload();
      } catch (err) {
        showToast(err?.message || '启动下载失败', 'error');
      }
    };
  }
  if ($('btnApplyUpdate')) {
    $('btnApplyUpdate').onclick = async () => {
      const ver = state.updateState?.latestVersion ? `v${state.updateState.latestVersion}` : '新版本';
      const confirmed = await showConfirmDialog({
        title: `安装更新并重启 (${ver})`,
        message: `确定立即退出并升级到 ${ver} 吗？`,
        detail: '本地数据库、密钥与会话记录保存在数据目录中，升级过程不会丢失个人数据。',
        confirmText: '立即安装并重启'
      });
      if (!confirmed) return;
      try {
        const snap = await api('/api/update/apply', { method: 'POST' });
        renderUpdateState(snap);
        showToast('正在应用更新并重启 ChorusCode…');
      } catch (err) {
        showToast(err?.message || '安装更新失败', 'error');
      }
    };
  }
  if ($('btnOpenReleasePage')) {
    $('btnOpenReleasePage').onclick = () => {
      if (state.updateState?.releaseUrl) window.open(state.updateState.releaseUrl, '_blank');
    };
  }
  if ($('btnUpdatePromptPrimary')) $('btnUpdatePromptPrimary').onclick = handleUpdatePromptPrimary;
  if ($('btnUpdatePromptSkip')) $('btnUpdatePromptSkip').onclick = skipCurrentUpdateVersion;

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
      await api(`/api/conversations/${id}`, { method: 'DELETE' });
      drafts.delete(id);
      await loadConversations();
      if (state.activeId === id) {
        clearActiveConversation();
      }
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
      await createWorkspaceCategory($('wsCatCreateInput')?.value);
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
          await renameWorkspaceCategory(catId, inp.value.trim());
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
      await createWorkspaceCategory(createInp.value);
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
    const ws = $('createWorkspace').value.trim() || state.settings.defaultWorkspace;
    const rawTitle = $('createTitle').value.trim();
    const useWt = $('createUseWorktree').checked;
    const usable = getExecutableAgents();

    if (state.createKind === 'group') {
      const slots = collectRoleSlotsFrom($('createMembersPicker'), 'create').filter((r) => r.agentId);
      if (slots.length === 0) { showToast('请至少配置一个角色', 'error'); return; }
      const usedHandles = new Set();
      const members = slots.map((r, idx) => {
        const ag = state.agents.find((a) => a.id === r.agentId);
        const effHandle = resolveUniqueHandle(usedHandles, r.handle, ag?.handle || `role${idx + 1}`);
        return {
          id: `draft_${idx}`,
          agentId: r.agentId,
          roleKey: r.roleKey || resolveBuiltInRole(r)?.key || '',
          displayName: r.roleTitle,
          memberHandle: effHandle,
          effectiveName: r.roleTitle || ag?.name || '',
          effectiveHandle: effHandle,
          rolePrompt: r.rolePrompt,
          isModerator: r.isModerator,
          modelOverride: r.modelOverride,
          agentName: ag?.name || '',
          agentHandle: ag?.handle || '',
          agentColor: ag?.color || '#6366F1',
          agentDefaultModel: ag?.defaultModel || '',
          agentCliDefaultModel: ag?.cliDefaultModel || '',
          agentAuthStatus: ag?.authStatus || 'unknown'
        };
      });
      if (state.eventSource) { state.eventSource.close(); state.eventSource = null; }
      state.activeId = null;
      state.detail = null;
      state.isRunning = false;
      state.userCollapsedDrawerInGroup = false;
      leaveSelection(crypto.randomUUID());
  state.draftRoom = {
        kind: 'group',
        teamId: null,
        teamName: '',
        customized: true,
        title: rawTitle || '新建协同群聊',
        titleCustomized: !!rawTitle,
        description: '',
        groupMode: $('createGroupMode').value,
        maxAutoHops: Number($('createMaxHops').value),
        requireStageApproval: !!$('createStageApproval')?.checked,
        workspacePath: ws,
        useWorktree: useWt,
        members
      };
    } else {
      const checked = [...document.querySelectorAll('input[name="pickAgent"]:checked')].map((el) => el.value);
      if (checked.length === 0) { showToast('请选择一个智能体', 'error'); return; }
      const ag = usable.find((a) => a.id === checked[0]) || usable[0];
      const members = checked.map((agentId, idx) => ({
        id: `draft_${idx}`,
        agentId,
        displayName: '',
        memberHandle: ag?.handle || '',
        effectiveName: ag?.name || '',
        effectiveHandle: ag?.handle || '',
        rolePrompt: document.querySelector(`[data-pick-role="${agentId}"]`)?.value?.trim() || '',
        isModerator: false,
        modelOverride: document.querySelector(`[data-pick-model="${agentId}"]`)?.value || '',
        agentName: ag?.name || '',
        agentHandle: ag?.handle || '',
        agentColor: ag?.color || '#6366F1',
        agentDefaultModel: ag?.defaultModel || '',
        agentCliDefaultModel: ag?.cliDefaultModel || '',
        agentAuthStatus: ag?.authStatus || 'unknown'
      }));
      if (state.eventSource) { state.eventSource.close(); state.eventSource = null; }
      state.activeId = null;
      state.detail = null;
      state.isRunning = false;
      leaveSelection(crypto.randomUUID());
  state.draftRoom = {
        kind: 'direct',
        teamId: null,
        customized: true,
        title: rawTitle || `${ag?.name || '智能体'} 单聊`,
        description: '',
        groupMode: 'mention',
        maxAutoHops: 1,
        workspacePath: ws,
        useWorktree: useWt,
        members
      };
    }

    $('modalCreate').hidden = true;
    renderConversationLists();
    renderDraftRoom();
  };

  $('groupModeSelect').onchange = async () => {
    if (state.draftRoom) {
      state.draftRoom.groupMode = $('groupModeSelect').value;
      state.draftRoom.customized = true;
      renderDraftRoom();
      return;
    }
    if (!state.activeId) return;
    if (!await writeRoomPart('conversation', '', { method: 'PATCH', body: JSON.stringify({ groupMode: $('groupModeSelect').value }) })) return;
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
    if (!await writeRoomPart('conversation', '', { method: 'PATCH', body: JSON.stringify({ maxAutoHops: Number($('maxHopsSelect').value) }) })) return;
    renderActiveConversation();
  };
  $('btnStop').onclick = async () => {
    if (state.activeId) await api(`/api/conversations/${state.activeId}/stop`, { method: 'POST' });
  };
  if ($('btnComposerStop')) {
    $('btnComposerStop').onclick = async () => {
      if (!state.activeId) return;
      await api(`/api/conversations/${state.activeId}/stop`, { method: 'POST' });
      showToast('已请求停止本轮执行');
    };
  }
  if ($('btnInterjectNow')) {
    $('btnInterjectNow').onclick = () => {
      const ta = $('composerInput');
      if (!state.activeId || !state.isRunning) return;
      state.mentionDock.open = false;
      $('mentionPopup').hidden = true;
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
          await api(`/api/conversations/${state.activeId}/queue/${encodeURIComponent(qid)}/interject`, { method: 'POST' });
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
            persistComposerSession();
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

  // Wire Composers + Auto-Grow Textareas
  const autoGrow = (ta) => {
    ta.style.height = 'auto';
    ta.style.height = `${Math.min(200, Math.max(44, ta.scrollHeight))}px`;
  };
  const wireComposer = (textarea, popup, mState, sendBtn, isDock = false) => {
    sendBtn.onclick = async () => {
      mState.open = false;
      popup.hidden = true;
      const mode = isDock && state.isRunning && state.activeId ? 'queue' : 'auto';
      sendFromComposer(textarea, mode).finally(() => autoGrow(textarea));
    };
    textarea.addEventListener('input', () => {
      autoGrow(textarea);
      persistComposerSession();
      updateComposerPopup(textarea, popup, mState);
    });
    textarea.addEventListener('keydown', (e) => {
      if (isImeKey(e)) return;
      if (e.key === 'Escape') {
        const shortcut = shortcutCommand(textarea);
        if (shortcut || mState.open) {
          e.preventDefault();
          e.stopPropagation();
          if (shortcut) {
            textarea.setRangeText('', shortcut.start, shortcut.end, 'end');
            shortcutRanges.delete(composerDraft());
          }
          mState.open = false;
          popup.hidden = true;
          return;
        }
      }
      if (mState.open) {
        if (e.key === 'ArrowDown') {
          e.preventDefault();
          mState.activeIdx = (mState.activeIdx + 1) % mState.items.length;
          renderComposerPopup(popup, mState);
          return;
        }
        if (e.key === 'ArrowUp') {
          e.preventDefault();
          mState.activeIdx = (mState.activeIdx - 1 + mState.items.length) % mState.items.length;
          renderComposerPopup(popup, mState);
          return;
        }
        if (e.key === 'Enter' || e.key === 'Tab') {
          e.preventDefault();
          applyPopupChoice(textarea, popup, mState, mState.activeIdx);
          return;
        }
      }
      const triggerInterject = isDock && state.isRunning && state.activeId && !e.isComposing && e.key === 'Enter' && (
        state.settings.sendOnEnter ? (e.ctrlKey || e.metaKey) : ((e.ctrlKey || e.metaKey) && e.shiftKey)
      );
      if (triggerInterject) {
        e.preventDefault();
        sendFromComposer(textarea, 'interject').finally(() => autoGrow(textarea));
        return;
      }
      const triggerSend = state.settings.sendOnEnter
        ? (e.key === 'Enter' && !e.shiftKey && !e.isComposing)
        : (e.key === 'Enter' && (e.ctrlKey || e.metaKey) && !e.isComposing);
      if (triggerSend) {
        e.preventDefault();
        const mode = isDock && state.isRunning && state.activeId ? 'queue' : 'auto';
        sendFromComposer(textarea, mode).finally(() => autoGrow(textarea));
      }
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
          if (!await writeRoomPart('members', `/members/${popState.memberId}`, {
            method: 'PATCH',
            body: JSON.stringify({ modelOverride, reasoningEffortOverride: effortOverride })
          })) return;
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
        renderDraftRoom();
        const m = state.draftRoom.members[idx];
        const eTxt = effortOverride ? `（默认思考：${shortEffortLabel(effortOverride)}）` : '';
        showToast(`${m.effectiveName || m.agentName} 模型已设为 ${modelLabel || '跟随默认'}${eTxt}`);
        return;
      }
      if (memberId && state.detail?.conversation) {
        if (!await writeRoomPart('members', `/members/${memberId}`, {
          method: 'PATCH',
          body: JSON.stringify({ modelOverride, reasoningEffortOverride: effortOverride })
        })) return;
        renderMentionChips();
        renderMembersPane();
        if (state.detail.conversation.kind === 'group') {
          renderGroupRoomChrome({
            title: state.detail.conversation.title,
            groupMode: state.detail.conversation.groupMode,
            maxAutoHops: state.detail.conversation.maxAutoHops,
            requireStageApproval: !!state.detail.conversation.requireStageApproval,
            workspacePath: state.detail.conversation.workspacePath,
            useWorktree: !!state.detail.conversation.worktreePath,
            branchName: state.detail.conversation.branchName,
            members: state.detail.members,
            isDraft: false
          });
        }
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
    if (btn) { $('composerInput').value += btn.dataset.insertMention; $('composerInput').focus(); }
  };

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
      const msg = findMsg(msgId);
      if (msg) updateMessageElement(msg, 'full');
      return;
    }
    const retryBtn = e.target.closest('[data-retry-msg]');
    if (retryBtn && state.activeId) {
      await api(`/api/conversations/${state.activeId}/messages/${retryBtn.dataset.retryMsg}/retry`, { method: 'POST' });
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
    const toggleCodeBtn = e.target.closest('[data-code-toggle]');
    if (toggleCodeBtn) {
      handleCodeBlockToggle(toggleCodeBtn);
      return;
    }
    const previewCodeBtn = e.target.closest('.btn-preview-code');
    if (previewCodeBtn) {
      const code = previewCodeBtn.closest('.code-block-wrap')?.querySelector('pre code')?.textContent;
      if (code !== undefined) {
        openInlineSnippetPreview(previewCodeBtn.dataset.previewLang || 'html', code);
      }
      return;
    }
    const copyBtn = e.target.closest('.btn-copy-code');
    if (copyBtn) {
      const code = copyBtn.closest('.code-block-wrap')?.querySelector('pre code')?.textContent;
      if (code !== undefined) {
        if (await copyText(code)) {
          copyBtn.textContent = '已复制';
          setTimeout(() => (copyBtn.textContent = '复制'), 1200);
        }
      }
      return;
    }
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
      const forked = await api(`/api/conversations/${state.activeId}/fork`, {
        method: 'POST',
        body: JSON.stringify({ upToMessageId: Number(forkBtn.dataset.forkMsg) })
      });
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
    await api(`/api/conversations/${id}/checkpoints/${cp}`, { method: 'DELETE' });
    if (id !== state.activeId) return;
    state.detail.checkpoints = state.detail.checkpoints.filter(x => x.id !== cp);
    $('modalCheckpoint').hidden = true;
    renderActiveConversation();
  };
  $('btnConfirmRestoreCp').onclick = async () => {
    if (!state.activeId || !state.pendingCheckpointId) return;
    const res = await api(`/api/conversations/${state.activeId}/checkpoints/${state.pendingCheckpointId}/restore`, {
      method: 'POST',
      body: JSON.stringify({
        restoreFiles: $('cpRestoreFiles').checked,
        truncateMessagesAfter: $('cpTruncateMsgs').checked
      })
    });
    $('modalCheckpoint').hidden = true;
    if (res.detail.conversation.id !== state.activeId) return;
    state.detail = res.detail;
    renderActiveConversation();
    showToast(res.message);
  };

  // Approval banner buttons
  $('approvalsBanner').onclick = async (e) => {
    const btn = e.target.closest('[data-resolve-apr]');
    if (!btn) return;
    await api(`/api/approvals/${btn.dataset.resolveApr}/resolve`, {
      method: 'POST',
      body: JSON.stringify({ approved: btn.dataset.aprOk === 'true' })
    });
  };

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
      const usedHandles = new Set(
        state.draftRoom.members.map((x) => (x.effectiveHandle || x.memberHandle || x.agentHandle || '').toLowerCase()).filter(Boolean)
      );
      const effHandle = resolveUniqueHandle(usedHandles, memberHandle, ag.handle);
      if (isModerator) state.draftRoom.members.forEach((m) => { m.isModerator = false; });
      state.draftRoom.members.push({
        id: `draft_${Date.now()}`,
        agentId: ag.id,
        displayName,
        memberHandle: effHandle,
        effectiveName: displayName || ag.name,
        effectiveHandle: effHandle,
        rolePrompt,
        isModerator,
        modelOverride: '',
        agentName: ag.name,
        agentHandle: ag.handle,
        agentColor: ag.color || '#6366F1',
        agentDefaultModel: ag.defaultModel || '',
        agentCliDefaultModel: ag.cliDefaultModel || '',
        agentAuthStatus: ag.authStatus || 'unknown'
      });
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
    if (!await writeRoomPart('members', `/members`, {
      method: 'POST',
      body: JSON.stringify({ agentId: pickedId, displayName, memberHandle, rolePrompt, isModerator })
    })) return;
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
      return;
    }
    const draftDelBtn = e.target.closest('[data-draft-del-idx]');
    if (draftDelBtn && state.draftRoom) {
      if (state.draftRoom.members.length <= 1) { showToast('群聊至少需保留 1 位角色', 'error'); return; }
      const idx = Number(draftDelBtn.dataset.draftDelIdx);
      state.draftRoom.members.splice(idx, 1);
      state.draftRoom.customized = true;
      renderDraftRoom();
      return;
    }

    if (!state.activeId) return;
    const modBtn = e.target.closest('[data-set-mod]');
    const resetBtn = e.target.closest('[data-reset-sess]');
    const remBtn = e.target.closest('[data-remove-member]');
    if (modBtn) {
      if (!await writeRoomPart('members', `/members/${modBtn.dataset.setMod}`, { method: 'PATCH', body: JSON.stringify({ isModerator: true }) })) return;
      renderActiveConversation();
    } else if (resetBtn) {
      await api(`/api/conversations/${state.activeId}/members/${resetBtn.dataset.resetSess}`, { method: 'PATCH', body: JSON.stringify({ resetSession: true }) });
      showToast('已重置该成员 CLI 上下文');
    } else if (remBtn) {
      if (!await writeRoomPart('members', `/members/${remBtn.dataset.removeMember}`, { method: 'DELETE' })) return;
      renderActiveConversation();
      await loadConversations();
    }
  };
  const saveDirtyMemberField = async (input) => {
    const id = input.dataset.nameMember || input.dataset.roleMember;
    const field = input.hasAttribute('data-name-member') ? 'name' : 'role';
    const key = `${state.activeId}:${id}:${field}`;
    const edit = pendingMemberFields.get(key);
    if (!edit || edit.value !== input.value) return;
    edit.focused = false;
    const body = JSON.stringify(field === 'name' ? { displayName: edit.value.trim() } : { rolePrompt: edit.value });
    if (!await writeRoomPart('members', `/members/${id}`, { method: 'PATCH', body })) return;
    if (pendingMemberFields.get(key) === edit) pendingMemberFields.delete(key);
    if (field === 'name') renderActiveConversation();
    showToast(field === 'name' ? '成员角色名已更新' : '成员职责已更新');
  };
  $('memberList').addEventListener('focusout', (e) => {
    const input = e.target.closest('[data-name-member], [data-role-member]');
    if (input && !restoringMemberFields && !state.draftRoom) saveDirtyMemberField(input);
  });
  $('memberList').addEventListener('input', (e) => {
    const input = e.target.closest('[data-name-member], [data-role-member]');
    if (input) {
      const id = input.dataset.nameMember || input.dataset.roleMember;
      const field = input.hasAttribute('data-name-member') ? 'name' : 'role';
      const key = `${state.activeId}:${id}:${field}`;
      const member = state.detail?.members.find(m => m.id === id);
      const base = (field === 'name' ? member?.displayName : member?.rolePrompt) || '';
      if (input.value === base) pendingMemberFields.delete(key);
      else {
        const edit = pendingMemberFields.get(key) || { focused: true };
        pendingMemberFields.set(key, { ...edit, value: input.value });
      }
    }
    if (!state.draftRoom) return;
    const draftRoleInp = e.target.closest('[data-draft-role-idx]');
    if (draftRoleInp) {
      const m = state.draftRoom.members[Number(draftRoleInp.dataset.draftRoleIdx)];
      if (m) {
        m.rolePrompt = draftRoleInp.value;
        state.draftRoom.customized = true;
      }
      return;
    }
    const draftNameInp = e.target.closest('[data-draft-name-idx]');
    if (draftNameInp) {
      const m = state.draftRoom.members[Number(draftNameInp.dataset.draftNameIdx)];
      if (m) {
        m.displayName = draftNameInp.value.trim();
        m.effectiveName = m.displayName || m.agentName;
        state.draftRoom.customized = true;
      }
    }
  });
  $('memberList').addEventListener('change', async (e) => {
    if (restoringMemberFields) return;
    if (state.draftRoom) {
      const draftNameInp = e.target.closest('[data-draft-name-idx]');
      if (draftNameInp) {
        const m = state.draftRoom.members[Number(draftNameInp.dataset.draftNameIdx)];
        if (m) {
          m.displayName = draftNameInp.value.trim();
          m.effectiveName = m.displayName || m.agentName;
          state.draftRoom.customized = true;
          renderDraftRoom();
        }
        return;
      }
      const draftHandleInp = e.target.closest('[data-draft-handle-idx]');
      if (draftHandleInp) {
        const idx = Number(draftHandleInp.dataset.draftHandleIdx);
        const m = state.draftRoom.members[idx];
        if (m) {
          const used = new Set(state.draftRoom.members.filter((_, i) => i !== idx).map((x) => (x.effectiveHandle || '').toLowerCase()));
          const eff = resolveUniqueHandle(used, draftHandleInp.value, m.agentHandle);
          m.memberHandle = eff;
          m.effectiveHandle = eff;
          state.draftRoom.customized = true;
          renderDraftRoom();
        }
        return;
      }
      const draftAgentSel = e.target.closest('[data-draft-agent-idx]');
      if (draftAgentSel) {
        const m = state.draftRoom.members[Number(draftAgentSel.dataset.draftAgentIdx)];
        const newAg = state.agents.find((a) => a.id === draftAgentSel.value);
        if (m && newAg) {
          m.agentId = newAg.id;
          m.agentName = newAg.name;
          m.agentHandle = newAg.handle;
          m.agentColor = newAg.color || '#6366F1';
          m.agentDefaultModel = newAg.defaultModel || '';
          m.agentCliDefaultModel = newAg.cliDefaultModel || '';
          m.agentAuthStatus = newAg.authStatus || 'unknown';
          m.modelOverride = '';
          if (!m.displayName) m.effectiveName = newAg.name;
          state.draftRoom.customized = true;
          renderDraftRoom();
        }
        return;
      }
      const draftRoleInp = e.target.closest('[data-draft-role-idx]');
      if (draftRoleInp) {
        const m = state.draftRoom.members[Number(draftRoleInp.dataset.draftRoleIdx)];
        if (m) {
          m.rolePrompt = draftRoleInp.value;
          state.draftRoom.customized = true;
        }
        return;
      }
      const draftModelSel = e.target.closest('[data-draft-model-idx]');
      if (draftModelSel) {
        const m = state.draftRoom.members[Number(draftModelSel.dataset.draftModelIdx)];
        if (m) {
          m.modelOverride = draftModelSel.value;
          state.draftRoom.customized = true;
          renderGroupRoomChrome({
            title: state.draftRoom.title,
            groupMode: state.draftRoom.groupMode,
            maxAutoHops: state.draftRoom.maxAutoHops,
            requireStageApproval: !!state.draftRoom.requireStageApproval,
            workspacePath: state.draftRoom.workspacePath,
            useWorktree: state.draftRoom.useWorktree,
            branchName: '',
            members: state.draftRoom.members,
            isDraft: true
          });
          renderMentionChipsFromList(state.draftRoom.members, true);
        }
        return;
      }
    }

    if (!state.activeId) return;
    const handleInp = e.target.closest('[data-handle-member]');
    if (handleInp) {
      const clean = handleInp.value.trim().replace(/^@+/, '');
      if (!clean) { renderMembersPane(); return; }
      if (!await writeRoomPart('members', `/members/${handleInp.dataset.handleMember}`, {
        method: 'PATCH',
        body: JSON.stringify({ memberHandle: clean })
      })) return;
      renderActiveConversation();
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
      if (!await writeRoomPart('members', `/members/${memberId}`, {
        method: 'PATCH',
        body: JSON.stringify({ modelOverride: modelSel.value })
      })) return;
      renderMentionChips();
      if (state.detail.conversation.kind === 'group') {
        renderGroupRoomChrome({
          title: state.detail.conversation.title,
          groupMode: state.detail.conversation.groupMode,
          maxAutoHops: state.detail.conversation.maxAutoHops,
          requireStageApproval: !!state.detail.conversation.requireStageApproval,
          workspacePath: state.detail.conversation.workspacePath,
          useWorktree: !!state.detail.conversation.worktreePath,
          branchName: state.detail.conversation.branchName,
          members: state.detail.members,
          isDraft: false
        });
      }
      const m = state.detail.members.find((x) => x.id === memberId);
      showToast(`${m?.effectiveName || m?.agentName || '成员'} 本会话模型已设为 ${modelSel.value || '跟随全局默认'}（不影响其他群聊）`);
    }
  });

  $('btnStartDelegate').onclick = async () => {
    if (!state.activeId) return;
    const id = state.activeId;
    $('btnStartDelegate').disabled = true;
    try {
      const dependencies = [...$('taskDependencies').querySelectorAll(':checked')].map(input => input.value);
      await api(`/api/conversations/${id}/delegate`, {
        method: 'POST', body: JSON.stringify({ targetAgentId: $('delegateAgentSelect').value, title: $('delegateTitle').value.trim(),
          prompt: $('delegatePrompt').value.trim(), useWorktree: $('delegateWorktree').checked, dependencies })
      });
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
    if (step) return api(`/api/tasks/${step.dataset.step}/step?accept=${step.dataset.accept}`,{method:'POST'});
    if (jump) await selectConversation(jump.dataset.jumpConv);
    else if (cancel) await api(`/api/tasks/${cancel.dataset.cancelTask}/cancel`, { method: 'POST' });
  };

  $('btnHandoff').onclick = workspace.handoff;

  $('btnRefreshGit').onclick = loadGitDiff;
  $('btnMergeWorktree').onclick = async () => {
    if (!state.activeId) return;
    const mergedId = state.activeId;
    const targetBranch = review.targetBranch();
    if (!targetBranch) return;
    if (!await showConfirmDialog({ title: '合并并清理工作树', message: `将 ${state.detail.conversation.branchName} 合并到 ${targetBranch}，成功后清理工作树。`, confirmText: '确认合并' }) || mergedId !== state.activeId) return;
    const res = await api(`/api/conversations/${mergedId}/git/merge`, {
      method: 'POST',
      body: JSON.stringify({ removeAfter: true, targetBranch })
    });
    showToast(res.message);
    if (mergedId !== state.activeId) return;
    await refreshActiveConversation();
    await loadGitDiff();
  };

  // Terminal
  document.querySelectorAll('[data-term-cmd]').forEach((btn) => {
    btn.onclick = () => runTerminalCommand(btn.dataset.termCmd);
  });
  $('btnTermRun').onclick = () => runTerminalCommand();
  $('btnTermKill').onclick = async () => {
    const runId = getTerminalSession().runId;
    if (runId) await api('/api/terminal/' + runId + '/kill', { method: 'POST' });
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
    const run = await api('/api/arena/start', {
      method: 'POST',
      body: JSON.stringify({
        conversationId: state.activeId,
        workspacePath: currentWorkspacePath(),
        prompt,
        agentAId: aId,
        agentBId: bId,
        modelA,
        modelB
      })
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
      const result = await api(`/api/arena/${id}/check`,{method:'POST',body:JSON.stringify({commands})});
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
    const res = await api(`/api/arena/${id}/adopt`, {
      method: 'POST',
      body: JSON.stringify({ side, mergeToMain: mode !== 'choose', cleanupWorktrees: mode === 'cleanup', targetBranch })
    });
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

  // Summary / PR modal
  $('btnRunSummarize').onclick = async () => {
    const id = state.activeId;
    if (!id || summaryRequest || summarySubmissions.has(id)) return;
    const controller = new AbortController();
    summaryRequest = controller;
    updateSummaryControls();
    try {
      const res = await api(`/api/conversations/${id}/summarize`, {
        method: 'POST',
        signal: controller.signal,
        body: JSON.stringify({ format: $('summaryFormatSelect').value })
      });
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

  $('btnFilterAgentsAll').onclick = () => {
    state.agentFilter = 'all';
    $('btnFilterAgentsAll').classList.add('active');
    $('btnFilterAgentsInstalled').classList.remove('active');
    renderAgentManagerList();
  };
  $('btnFilterAgentsInstalled').onclick = () => {
    state.agentFilter = 'installed';
    $('btnFilterAgentsInstalled').classList.add('active');
    $('btnFilterAgentsAll').classList.remove('active');
    renderAgentManagerList();
  };
  $('btnCancelInstall').onclick = () => { state.installAbortCtrl?.abort(); };
  $('btnCloseInstallLog').onclick = () => { $('agentInstallConsole').hidden = true; };

  $('btnRediscoverAgents').onclick = async () => {
    state.agents = await api('/api/agents/discover', { method: 'POST' });
    await loadAgents();
    renderAgentManagerList();
    showToast('本机 CLI 探测完成');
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
      const id = toggleKeyBtn.dataset.mgrToggleKey;
      const inp = document.querySelector(`[data-mgr-apikey="${id}"]`);
      if (inp) {
        const show = inp.type === 'password';
        inp.type = show ? 'text' : 'password';
        toggleKeyBtn.textContent = show ? '🙈' : '👁';
      }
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
      const res = await api(`/api/agents/${encodeURIComponent(id)}/login`, { method: 'POST' });
      showToast(res.message || '已打开原生 CLI 登录终端，完成后请点击刷新登录态');
      return;
    }
    const refreshAuthBtn = e.target.closest('[data-mgr-refresh-auth]');
    if (refreshAuthBtn) {
      const id = refreshAuthBtn.dataset.mgrRefreshAuth;
      await api(`/api/agents/${encodeURIComponent(id)}/refresh-auth`, { method: 'POST' });
      await loadAgents();
      renderAgentManagerList();
      showToast('已刷新 CLI 安装与登录状态');
      return;
    }
    const refreshModelsBtn = e.target.closest('[data-mgr-refresh-models]');
    if (refreshModelsBtn) {
      const id = refreshModelsBtn.dataset.mgrRefreshModels;
      const isRelayHost = e.currentTarget.id === 'relayManagerList';
      const card = document.querySelector(`[data-mgr-agent="${CSS.escape(id)}"]`);
      if (isRelayHost && state.dirtyAgentIds.has(id) && card) {
        const endpointEl = card.querySelector('[data-mgr-baseurl]');
        const keyEl = card.querySelector('[data-mgr-apikey]');
        const selEl = card.querySelector(`[data-mgr-model-select="${CSS.escape(id)}"]`);
        const mdlInp = card.querySelector(`[data-mgr-model="${CSS.escape(id)}"]`);
        const statusEl = card.querySelector(`[data-relay-card-status="${CSS.escape(id)}"]`);
        if (endpointEl && !endpointEl.reportValidity()) return;
        refreshModelsBtn.disabled = true;
        if (statusEl) { statusEl.className = 'rc-desc relay-card-status'; statusEl.textContent = '正在按当前输入预览拉取模型目录…'; }
        try {
          const suppliedKey = card.querySelector('[data-mgr-clear-key]')?.checked ? '' : (keyEl?.value?.trim() || null);
          const protocolVal = card.querySelector('[data-mgr-protocol]')?.value || 'openai-completions';
          const res = await api('/api/relays/probe-models', {
            method: 'POST',
            body: JSON.stringify({
              customBaseUrl: endpointEl?.value.trim() || '',
              customApiKey: suppliedKey,
              agentId: id,
              protocol: protocolVal
            })
          });
          const models = res?.models || [];
          if (selEl) {
            const curVal = mdlInp?.value.trim() || '';
            const fakeAgent = { id, driver: 'OpenAiCompatible', availableModels: models, defaultModel: curVal, cliDefaultModel: models[0]?.id || '' };
            const { html, isCustomSelected } = buildAgentModelOptionsHtml(fakeAgent, curVal, true, '使用目录默认模型');
            selEl.innerHTML = html;
            if (!curVal && models.length > 0 && mdlInp) {
              mdlInp.value = models[0].id;
              selEl.value = models[0].id;
              mdlInp.hidden = true;
            } else if (mdlInp) {
              mdlInp.hidden = !isCustomSelected;
            }
            syncCustomSelect(selEl);
          }
          const msgText = res?.ok
            ? `已预览拉取 ${models.length} 个模型（${res.latencyMs}ms），请点击「保存配置」生效`
            : `${res?.status || '未拉取到模型'}`;
          if (statusEl) {
            statusEl.className = `rc-desc relay-card-status ${res?.ok ? 'is-ok' : 'is-warn'}`;
            statusEl.textContent = msgText;
          }
          showToast(msgText, res?.ok ? 'info' : 'error');
        } catch (err) {
          if (statusEl) {
            statusEl.className = 'rc-desc relay-card-status is-err';
            statusEl.textContent = err.message || '预览拉取失败';
          }
          showToast(err.message || '刷新模型失败。', 'error');
        } finally {
          refreshModelsBtn.disabled = false;
        }
        return;
      }

      refreshModelsBtn.disabled = true;
      try {
        const updated = await api(`/api/agents/${encodeURIComponent(id)}/refresh-models`, { method: 'POST' });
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
      const card = document.querySelector(`[data-mgr-agent="${CSS.escape(id)}"]`);
      if (!card) return;
      const endpointEl = card.querySelector('[data-mgr-baseurl]');
      const keyEl = card.querySelector('[data-mgr-apikey]');
      const mdlInp = card.querySelector(`[data-mgr-model="${CSS.escape(id)}"]`);
      const statusEl = card.querySelector(`[data-relay-card-status="${CSS.escape(id)}"]`);
      if (endpointEl && !endpointEl.reportValidity()) return;

      testRelayBtn.disabled = true;
      if (statusEl) { statusEl.className = 'rc-desc relay-card-status'; statusEl.textContent = '正在测试连接…'; }
      try {
        const suppliedKey = card.querySelector('[data-mgr-clear-key]')?.checked ? '' : (keyEl?.value?.trim() || null);
        const protocolVal = card.querySelector('[data-mgr-protocol]')?.value || 'openai-completions';
        const res = await api('/api/relays/test-connection', {
          method: 'POST',
          body: JSON.stringify({
            customBaseUrl: endpointEl?.value.trim() || '',
            customApiKey: suppliedKey,
            model: mdlInp?.value.trim() || '',
            agentId: id,
            protocol: protocolVal
          })
        });
        workspace.updateRelay(id, res);
        if (statusEl) {
          statusEl.className = `rc-desc relay-card-status ${res?.ok ? 'is-ok' : 'is-err'}`;
          statusEl.textContent = res?.message || (res?.ok ? '连接成功' : '连接失败');
        }
        showToast(res?.message || (res?.ok ? '连接成功' : '连接失败'), res?.ok ? 'info' : 'error');
      } catch (err) {
        if (statusEl) {
          statusEl.className = 'rc-desc relay-card-status is-err';
          statusEl.textContent = err.message || '测试连接失败';
        }
        showToast(err.message || '测试连接失败', 'error');
      } finally {
        testRelayBtn.disabled = false;
      }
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
    const id = card.dataset.mgrAgent;
    state.dirtyAgentIds.add(id);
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
      const id = protoSel.dataset.mgrProtocol;
      const card = protoSel.closest('[data-mgr-agent]');
      if (card) {
        const pill = card.querySelector('[data-mgr-proto-pill]');
        if (pill) pill.textContent = providerProtocolLabel(protoSel.value);
        const compatEl = card.querySelector(`[data-mgr-compat="${CSS.escape(id)}"]`);
        if (compatEl) {
          const compatNames = getCompatibleCliNamesForProtocol(protoSel.value);
          compatEl.innerHTML = `<span class="rc-desc" style="font-size:11px;">可借用 CLI:</span>` +
            (compatNames.length
              ? compatNames.map((n) => `<span class="provider-compat-pill">${escapeHtml(n)}</span>`).join('')
              : '<span class="rc-desc">暂无兼容 CLI</span>');
        }
      }
      return;
    }
    const sel = e.target.closest('[data-mgr-model-select]');
    if (!sel) return;
    const id = sel.dataset.mgrModelSelect;
    const inp = document.querySelector(`[data-mgr-model="${id}"]`);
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
  const validateRelayFormEndpoint = () => {
    const endpoint = $('relayEndpoint');
    const status = $('relayFormStatus');
    let url;
    try { url = new URL(endpoint.value.trim()); } catch {}
    if (!url || !['http:', 'https:'].includes(url.protocol) || url.username || url.password || url.hash) {
      status.className = 'rc-desc relay-form-status is-err';
      status.textContent = '请输入有效的 HTTP(S) 端点，密钥请单独填写。';
      endpoint.setAttribute('aria-invalid', 'true');
      endpoint.focus();
      return null;
    }
    endpoint.removeAttribute('aria-invalid');
    return url;
  };

  if ($('btnToggleRelayKey') && $('relayApiKey')) {
    $('btnToggleRelayKey').onclick = () => {
      const inp = $('relayApiKey');
      const show = inp.type === 'password';
      inp.type = show ? 'text' : 'password';
      $('btnToggleRelayKey').textContent = show ? '🙈' : '👁';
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
    $('btnProbeRelayModels').onclick = async () => {
      const url = validateRelayFormEndpoint();
      if (!url) return;
      const btn = $('btnProbeRelayModels');
      const status = $('relayFormStatus');
      btn.disabled = true;
      status.className = 'rc-desc relay-form-status';
      status.textContent = '正在从 /models 拉取可用模型…';
      try {
        const res = await api('/api/relays/probe-models', {
          method: 'POST',
          body: JSON.stringify({
            customBaseUrl: url.href,
            customApiKey: $('relayApiKey').value.trim() || null,
            protocol: $('relayProtocol')?.value || 'openai-completions'
          })
        });
        const models = res?.models || [];
        const sel = $('relayModelSelect');
        if (sel) {
          const typed = $('relayModel').value.trim();
          const fakeAgent = { id: 'relay-preview', driver: 'OpenAiCompatible', availableModels: models, defaultModel: typed, cliDefaultModel: models[0]?.id || '' };
          sel.innerHTML = buildAgentModelOptionsHtml(fakeAgent, typed, true, '自动使用目录首个模型').html;
          if (!typed && models.length > 0) {
            sel.value = models[0].id;
            $('relayModel').value = models[0].id;
          }
          syncCustomSelect(sel);
        }
        status.className = `rc-desc relay-form-status ${res?.ok ? 'is-ok' : 'is-warn'}`;
        status.textContent = res?.ok
          ? `✅ 已拉取 ${models.length} 个模型（${res.latencyMs}ms），可在上方「默认模型」中选择后添加`
          : `⚠️ ${res?.status || '未能拉取模型目录'}`;
      } catch (err) {
        status.className = 'rc-desc relay-form-status is-err';
        status.textContent = err.message || '拉取模型失败';
      } finally {
        btn.disabled = false;
      }
    };
  }

  if ($('btnTestRelayConn')) {
    $('btnTestRelayConn').onclick = async () => {
      const url = validateRelayFormEndpoint();
      if (!url) return;
      const btn = $('btnTestRelayConn');
      const status = $('relayFormStatus');
      btn.disabled = true;
      status.className = 'rc-desc relay-form-status';
      status.textContent = '正在向模型提供方发送测试请求…';
      try {
        const res = await api('/api/relays/test-connection', {
          method: 'POST',
          body: JSON.stringify({
            customBaseUrl: url.href,
            customApiKey: $('relayApiKey').value.trim() || null,
            model: $('relayModel').value.trim() || '',
            protocol: $('relayProtocol')?.value || 'openai-completions'
          })
        });
        status.className = `rc-desc relay-form-status ${res?.ok ? 'is-ok' : 'is-err'}`;
        status.textContent = (res?.ok ? '✅ ' : '❌ ') + (res?.message || (res?.ok ? '连接成功' : '连接失败'));
      } catch (err) {
        status.className = 'rc-desc relay-form-status is-err';
        status.textContent = err.message || '测试连接失败';
      } finally {
        btn.disabled = false;
      }
    };
  }

  $('relayForm').addEventListener('submit', async (e) => {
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
    status.className = 'rc-desc relay-form-status';
    status.textContent = '正在保存并获取模型目录…';
    try {
      const relay = await api('/api/agents', {
        method: 'POST',
        body: JSON.stringify({
          name,
          handle,
          driver: 'OpenAiCompatible',
          protocol: $('relayProtocol')?.value || 'openai-completions',
          customBaseUrl: url.href,
          customApiKey: $('relayApiKey').value.trim(),
          defaultModel: modelVal,
          enabled: true
        })
      });
      e.target.reset();
      if ($('relayProtocol')) syncCustomSelect($('relayProtocol'));
      if ($('relayApiKey')) $('relayApiKey').type = 'password';
      if ($('btnToggleRelayKey')) $('btnToggleRelayKey').textContent = '👁';
      if ($('relayModelSelect')) {
        $('relayModelSelect').innerHTML = '<option value="">自动使用目录首个模型</option><option value="__custom__">✎ 手动输入模型 ID…</option>';
        syncCustomSelect($('relayModelSelect'));
      }
      status.className = `rc-desc relay-form-status ${relay?.availableModels?.length || relay?.defaultModel ? 'is-ok' : 'is-warn'}`;
      status.textContent = '已添加 ' + relay.name + '。' + (relay.modelDiscoveryStatus || '');
      await loadAgents();
      renderAgentManagerList();
    } catch (err) {
      status.className = 'rc-desc relay-form-status is-err';
      status.textContent = err.message || '添加失败，请检查端点后重试。';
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
    await api('/api/agents', {
      method: 'POST',
      body: JSON.stringify({
        name, handle, driver, commandPath: cmd,
        commandArgs,
        color: $('customColor').value.trim() || '#FBBF24', enabled: true
      })
    });
    $('customName').value = ''; $('customHandle').value = ''; $('customCmd').value = ''; $('customArgs').value = '';
    await loadAgents();
    renderAgentManagerList();
    showToast(`已添加 ${name}`);
  };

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
  $('globalSearchInput').addEventListener('input', () => {
    searchRequest++;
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
    const modeBtn = e.target.closest('[data-preview-mode]');
    if (modeBtn && previewState.currentData) {
      previewState.viewMode = modeBtn.dataset.previewMode;
      const curTab = getActiveWorkbenchTab();
      if (curTab && curTab.kind === 'file') curTab.viewMode = previewState.viewMode;
      renderLocalPreviewHeader();
      renderLocalPreviewBody();
      return;
    }
    const zoomBtn = e.target.closest('[data-preview-zoom]');
    if (zoomBtn && previewState.currentData) {
      previewState.imageZoom = zoomBtn.dataset.previewZoom;
      const curTab = getActiveWorkbenchTab();
      if (curTab && curTab.kind === 'file') curTab.imageZoom = previewState.imageZoom;
      renderLocalPreviewHeader();
      renderLocalPreviewBody();
    }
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
    const toggleCodeBtn = e.target.closest('[data-code-toggle]');
    if (toggleCodeBtn) {
      handleCodeBlockToggle(toggleCodeBtn);
      return;
    }
    const previewCodeBtn = e.target.closest('.btn-preview-code');
    if (previewCodeBtn) {
      const code = previewCodeBtn.closest('.code-block-wrap')?.querySelector('pre code')?.textContent;
      if (code !== undefined) openInlineSnippetPreview(previewCodeBtn.dataset.previewLang || 'html', code);
      return;
    }
    const copyCodeBtn = e.target.closest('.btn-copy-code');
    if (copyCodeBtn) {
      const code = copyCodeBtn.closest('.code-block-wrap')?.querySelector('pre code')?.textContent;
      if (code !== undefined && await copyText(code)) {
        copyCodeBtn.textContent = '已复制';
        setTimeout(() => (copyCodeBtn.textContent = '复制'), 1200);
      }
      return;
    }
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
  buildAgentModelOptionsHtml, classifyToolCall, renderToolRefs, renderMarkdown, escapeHtml });
const failoverSettings = createFailoverSettings({ state, escapeHtml, getExecutableAgents });
const agentSwitch = createAgentSwitch({ state, api: (...args) => api(...args), escapeHtml, showToast,
  getExecutableAgents, buildAgentModelOptionsHtml, getAgentSupportedEfforts, refreshActiveConversation, loadConversations });
const inbox = initInbox({ state, $, api, escapeHtml, showToast, loadConversations, renderConversationLists,
  selectConversation, jumpToSearchHit, openWorkbenchTool, basename });
const review = initReview({ state, $, api, escapeHtml, showToast, showConfirmDialog });
const workspace = initWorkspace({ state, $, api, escapeHtml, showToast, showConfirmDialog, syncCustomSelect,
  buildAgentModelOptionsHtml, loadConversations, selectConversation, renderHeroState, renderAttachmentStrips,
  normalizeSessionDraft, composerInput, composerDraft, updatePermissionPills });
window.addEventListener('beforeunload', persistComposerSession);
restoreComposerSession();
init();
