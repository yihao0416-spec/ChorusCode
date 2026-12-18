const PROVIDER_ROUTE_PREFIX = 'relay::';
export const REASONING_ORDER = ['minimal', 'low', 'medium', 'high', 'xhigh', 'max', 'ultra'];
const AGY_EFFORT_SUFFIXES = ['ultra', 'max', 'xhigh', 'high', 'medium', 'low', 'minimal'];

export function parseProviderModelRoute(value) {
  const raw = String(value || '').trim();
  if (!raw.startsWith(PROVIDER_ROUTE_PREFIX)) return null;
  const rest = raw.slice(PROVIDER_ROUTE_PREFIX.length);
  const sep = rest.indexOf('::');
  if (sep <= 0) return null;
  const providerId = rest.slice(0, sep).trim();
  const modelId = rest.slice(sep + 2).trim();
  if (!providerId || !modelId) return null;
  return { providerId, modelId };
}

export function encodeProviderModelRoute(providerId, modelId) {
  return `${PROVIDER_ROUTE_PREFIX}${String(providerId || '').trim()}::${String(modelId || '').trim()}`;
}

export function normalizeEffortId(v) {
  const s = String(v || '').trim().toLowerCase();
  if (!s || s === 'auto') return 'auto';
  if (s === 'none' || s === 'off') return 'minimal';
  if (['extra_high', 'extra-high', 'very_high'].includes(s)) return 'xhigh';
  return REASONING_ORDER.includes(s) ? s : 'auto';
}

export function splitModelEffortSuffix(modelId) {
  const raw = String(modelId || '').trim();
  for (const tag of AGY_EFFORT_SUFFIXES) {
    const suf = `-${tag}`;
    if (raw.toLowerCase().endsWith(suf) && raw.length > suf.length) {
      return { base: raw.slice(0, -suf.length), tag };
    }
  }
  return { base: raw, tag: null };
}

export function isAntigravityAgent(agent) {
  const command = String(agent?.commandPath || '').split(/[\\/]/).pop().replace(/\.(exe|cmd|bat)$/i, '').toLowerCase();
  return String(agent?.id || '').toLowerCase() === 'antigravity' || command === 'agy' || command === 'antigravity';
}

function declaredLevels(models, modelId) {
  if (!Array.isArray(models)) return [];
  for (const model of models) {
    if (String(model?.id || model?.name || '').toLowerCase() !== modelId.toLowerCase()) continue;
    const levels = model?.supportedEfforts ?? model?.SupportedEfforts;
    if (!Array.isArray(levels)) continue;
    const normalized = levels.map(normalizeEffortId);
    const valid = REASONING_ORDER.filter((level) => normalized.includes(level));
    if (valid.length) return valid;
  }
  return [];
}

export function resolveModelEfforts(agent, explicitModelId, agents = []) {
  if (!agent) return { mode: 'none', levels: [] };
  const raw = String(explicitModelId || agent.defaultModel || agent.cliDefaultModel || '').trim();
  const route = parseProviderModelRoute(raw);
  const modelId = route ? route.modelId : raw;
  const provider = route && agents.find((a) => a.id === route.providerId);
  const available = Array.isArray(agent.availableModels) ? agent.availableModels : [];
  let levels = declaredLevels(provider?.availableModels, modelId);
  if (!levels.length) levels = declaredLevels(available, modelId);
  const fixed = (defaults) => ({ mode: 'fixed', levels: levels.length ? levels : defaults });
  const driver = String(agent.driver || '');
  const id = String(agent.id || '').toLowerCase();
  const standard = ['low', 'medium', 'high', 'xhigh'];
  const extended = [...standard, 'max'];
  if (driver === 'Codex' || id === 'codex') return fixed(standard);
  if (driver === 'Claude' || id === 'claude') return fixed(extended);
  if (driver === 'OpenCode' || id === 'opencode') return fixed(['minimal', 'low', 'medium', 'high', 'max']);
  if (isAntigravityAgent(agent)) {
    const { base, tag } = splitModelEffortSuffix(modelId);
    if (route || !tag) return fixed(extended);
    // For AGY variants each level requires a corresponding model ID.
    const variants = new Set([tag]);
    for (const model of available) {
      const sibling = splitModelEffortSuffix(typeof model === 'string' ? model : model?.id || model?.name);
      if (sibling.tag && sibling.base.toLowerCase() === base.toLowerCase()) variants.add(sibling.tag);
    }
    return { mode: 'fixed', levels: REASONING_ORDER.filter((level) => variants.has(level)) };
  }
  if (driver === 'OpenAiCompatible') {
    const highRange = ['opus', 'max', 'o3', 'o4', 'r1', 'gpt-5', 'gpt-6'].some((kw) => modelId.toLowerCase().includes(kw));
    return fixed(highRange ? extended : standard);
  }
  if (driver === 'Acp') return levels.length ? { mode: 'fixed', levels } : { mode: 'dynamic', levels: REASONING_ORDER };
  return { mode: 'none', levels: [] };
}
