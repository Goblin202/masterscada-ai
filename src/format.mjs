// Tool result → MCP text. Everything a tool returns stays in the model's context for the rest of the
// session and is re-read on every following turn, so responses are kept compact and hard-capped.

// ~16K characters ≈ 5–7K tokens of mixed Cyrillic/JSON. Override with MS4_MCP_MAX_CHARS.
export const MAX_CHARS = Math.max(2000, Number(process.env.MS4_MCP_MAX_CHARS) || 16000);

const replacer = (_, v) => typeof v === 'bigint' ? v.toString() : v;

export function formatResult(value, max = MAX_CHARS) {
  let text;
  // {__text: "..."} — a pre-formatted plain-text body (editor_tree): header as JSON, body without JSON escaping.
  if (value && typeof value === 'object' && !Array.isArray(value) && typeof value.__text === 'string') {
    const { __text, ...head } = value;
    const body = __text.replace(/\n$/, '');
    text = JSON.stringify(head, replacer) + (body ? '\n' + body : '');
  } else {
    text = JSON.stringify(value, replacer) ?? 'null';
  }
  if (text.length <= max) return text;
  return text.slice(0, max) +
    `\n…[ОБРЕЗАНО: ответ ${text.length} символов, показано ${max}. Сузьте запрос: root, filter, query, limit/offset, ` +
    'props=false, links=false, depth; в editor_script возвращайте только нужные поля.]';
}
