const PROVIDER_ROUTE_PREFIX = 'relay::';
export const REASONING_ORDER = ['minimal', 'low', 'medium', 'high', 'xhigh', 'max', 'ultra'];

export function agentIdKey(value) {
  return String(value ?? '').trim().toLowerCase();
}

export function isModelProviderAgent(agent) {
  return agent?.driver === 'OpenAiCompatible';
}

export function isExecutableAgent(agent) {
  return !!(agent?.id && agent.installed && agent.enabled && !isModelProviderAgent(agent));
}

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
  for (const tag of REASONING_ORDER) {
    const suf = `-${tag}`;
    if (raw.toLowerCase().endsWith(suf) && raw.length > suf.length) {
      return { base: raw.slice(0, -suf.length), tag };
    }
  }
  return { base: raw, tag: null };
}

export function modelEffortKey(agentId, modelId) {
  const id = String(agentId || '').trim().toLowerCase();
  const base = parseProviderModelRoute(modelId) ? modelId : splitModelEffortSuffix(modelId).base;
  return id && base ? `${id}::${base.trim().toLowerCase()}` : '';
}

export function savedModelEffort(settings, agent, modelId) {
  if (!agent) return '';
  const model = String(modelId || agent.defaultModel || agent.cliDefaultModel || '').trim();
  const map = settings?.modelDefaultEfforts;
  if (!map || typeof map !== 'object') return '';
  const route = parseProviderModelRoute(model);
  const local = route?.modelId || model;
  const exact = `${agent.id}::${local}`.toLowerCase();
  const keys = [exact, modelEffortKey(agent.id, local)];
  if (route) keys.unshift(modelEffortKey(agent.id, model));
  for (const key of keys) {
    if (!key) continue;
    let raw = map[key];
    if (raw === undefined) {
      // Server-side ModelDefaultEfforts is OrdinalIgnoreCase; JSON object keys are not.
      const hit = Object.keys(map).find((k) => k.toLowerCase() === key);
      if (hit !== undefined) raw = map[hit];
    }
    const level = normalizeEffortId(raw);
    if (level !== 'auto') return level;
  }
  return '';
}

export function isAntigravityAgent(agent) {
  const command = String(agent?.commandPath || '').split(/[\\/]/).pop().replace(/\.(exe|cmd|bat)$/i, '').toLowerCase();
  return String(agent?.id || '').toLowerCase() === 'antigravity' || command === 'agy' || command === 'antigravity';
}

function declaredLevels(models, modelId) {
  if (!Array.isArray(models)) return null;
  for (const model of models) {
    const id = typeof model === 'string' ? model : (model?.id || model?.name);
    if (String(id || '').toLowerCase() !== modelId.toLowerCase()) continue;
    const raw = model?.supportedEfforts ?? model?.SupportedEfforts;
    if (!Array.isArray(raw) || !raw.length) continue;
    const normalized = raw.map(normalizeEffortId);
    return REASONING_ORDER.filter((level) => normalized.includes(level));
  }
  return null;
}

export function resolveModelEfforts(agent, explicitModelId, agents = []) {
  if (!agent) return { mode: 'none', levels: [] };
  const raw = String(explicitModelId || agent.defaultModel || agent.cliDefaultModel || '').trim();
  const route = parseProviderModelRoute(raw);
  const modelId = route ? route.modelId : raw;
  const provider = route && Array.isArray(agents)
    ? agents.find((a) => isModelProviderAgent(a) && String(a.id) === route.providerId)
    : null;
  const available = Array.isArray(agent.availableModels) ? agent.availableModels : [];
  // Borrowed routes resolve capabilities from the provider catalog first, matching
  // ModelProviderRouting (which only prepends models that declare SupportedEfforts).
  const levels = (provider ? declaredLevels(provider.availableModels, modelId) : null)
    ?? declaredLevels(available, modelId);
  const fixed = (defaults) => ({ mode: 'fixed', levels: levels ?? defaults });
  const driver = String(agent.driver || '');
  const id = String(agent.id || '').toLowerCase();
  const standard = ['low', 'medium', 'high', 'xhigh'];
  const extended = [...standard, 'max'];
  if (driver === 'Codex' || id === 'codex') return fixed(standard);
  if (driver === 'Claude' || id === 'claude') return fixed(extended);
  if (driver === 'OpenCode' || id === 'opencode') return fixed(['minimal', 'low', 'medium', 'high', 'max']);
  if (isAntigravityAgent(agent)) {
    const { base, tag } = splitModelEffortSuffix(modelId);
    if (!route && tag) {
      // Native AGY effort variants are model IDs; runtime swaps --model by sibling ID.
      const variants = new Set([tag]);
      for (const model of available) {
        const sibling = splitModelEffortSuffix(typeof model === 'string' ? model : model?.id || model?.name);
        if (sibling.tag && sibling.base.toLowerCase() === base.toLowerCase()) variants.add(sibling.tag);
      }
      return { mode: 'fixed', levels: REASONING_ORDER.filter((level) => variants.has(level)) };
    }
    return fixed(extended);
  }
  if (driver === 'OpenAiCompatible') {
    const highRange = ['opus', 'max', 'o3', 'o4', 'r1', 'gpt-5', 'gpt-6'].some((kw) => modelId.toLowerCase().includes(kw));
    return fixed(highRange ? extended : standard);
  }
  if (driver === 'Acp') return levels?.length ? { mode: 'fixed', levels } : { mode: 'dynamic', levels: REASONING_ORDER };
  return { mode: 'none', levels: [] };
}
