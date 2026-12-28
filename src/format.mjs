// Tool result → MCP text. Everything a tool returns stays in the model's context for the rest of the
// session and is re-read on every following turn, so responses are kept compact and hard-capped.

// ~16K characters ≈ 5–7K tokens of mixed Cyrillic/JSON. Override with MS4_MCP_MAX_CHARS.
export const MAX_CHARS = Math.max(2000, Number(process.env.MS4_MCP_MAX_CHARS) || 16000);

const replacer = (_, v) => typeof v === 'bigint' ? v.toString() : v;
const json = v => JSON.stringify(v, replacer) ?? 'null';
// Room left for the note about what was left out.
const NOTE = 300;

// The largest n in 1..count for which size(n) fits, or 0.
function fit(count, size, max) {
  let lo = 0, hi = count;
  while (lo < hi) { const mid = (lo + hi + 1) >> 1; if (size(mid) <= max) lo = mid; else hi = mid - 1; }
  return lo;
}

// A long list is cut between items, never inside one: the answer stays valid JSON and says where to continue.
function trimList(value, max) {
  const key = ['elements', 'rows', 'errors'].find(k => Array.isArray(value[k]) && value[k].length > 1);
  if (!key) return null;
  const all = value[key], offset = Number(value.offset) || 0;
  const page = n => {
    const shown = { ...value, [key]: all.slice(0, n) };
    if (key === 'elements') {
      shown.count = n; shown.truncated = true;
      // Only the links of the elements shown: the rest comes with their own page.
      if (Array.isArray(value.links)) {
        const names = shown.elements.map(e => `Схема.${e.name}`);
        shown.links = value.links.filter(l => [...(l.from ?? []), ...(l.to ?? [])].some(p => names.some(s => p === s || p.startsWith(s + '.'))));
      }
    }
    if (key !== 'errors') shown.nextOffset = offset + n;
    shown.cut = `показано ${n} из ${all.length}: ответ больше ${max} символов. ` + (key === 'errors' ? 'Уменьшите limit.'
      : `Дальше offset=${offset + n}` + (key === 'elements' ? '; короче — props=false, links=false.' : '; короче — меньше limit или props.'));
    return shown;
  };
  const n = fit(all.length - 1, k => json(page(k)).length, max);
  return n ? json(page(n)) : null;
}

export function formatResult(value, max = MAX_CHARS) {
  // {__text: "..."} — a pre-formatted plain-text body (editor_tree): header as JSON, body without JSON escaping.
  if (value && typeof value === 'object' && !Array.isArray(value) && typeof value.__text === 'string') {
    const { __text, ...head } = value;
    const body = __text.replace(/\n$/, ''), header = json(head);
    const text = header + (body ? '\n' + body : '');
    if (text.length <= max) return text;
    const end = body.lastIndexOf('\n', max - header.length - NOTE);
    if (end <= 0) return hardCut(text, max);
    const shown = body.slice(0, end), n = shown.split('\n').length, total = body.split('\n').length;
    return `${header}\n${shown}\n…[показано строк ${n} из ${total}. ` + (head.offset != null ? `Дальше offset=${Number(head.offset) + n}, ` : 'Сузьте запрос: ') + 'id/root ниже по дереву, depth, limit.]';
  }
  const text = json(value);
  if (text.length <= max) return text;
  if (Array.isArray(value) && value.length > 1) {
    const n = fit(value.length - 1, k => json(value.slice(0, k)).length + NOTE, max);
    if (n) return `${json(value.slice(0, n))}\n…[показано ${n} из ${value.length}. Запросите остальные отдельно или добавьте filter.]`;
  }
  return (value && typeof value === 'object' && !Array.isArray(value) && trimList(value, max)) || hardCut(text, max);
}

const hardCut = (text, max) => text.slice(0, max) +
  `\n…[ОБРЕЗАНО: ответ ${text.length} символов, показано ${max}. Сузьте запрос: root, filter, query, limit/offset, ` +
  'props=false, links=false, depth; в editor_script возвращайте только нужные поля.]';
