// Parser de markdown mínimo e seguro (sem HTML) para a explicação da IA.
// Suporta títulos (#..####), parágrafos, listas (-, *, 1.), blocos de código (```),
// citações (>), negrito (**), itálico (*/_), código inline (`) e separador (---).

export type Inline = { t: 'text' | 'b' | 'i' | 'code'; v: string };

export type Block =
  | { type: 'h'; level: number; inlines: Inline[] }
  | { type: 'p'; inlines: Inline[] }
  | { type: 'quote'; inlines: Inline[] }
  | { type: 'ul' | 'ol'; items: Inline[][]; start: number }
  | { type: 'code'; text: string }
  | { type: 'hr' };

export function parseInline(text: string): Inline[] {
  const out: Inline[] = [];
  // `_`/`__` só marcam ênfase fora de palavras: nomes como IRQL_NOT_LESS_OR_EQUAL ou
  // amdkmdag_sys ficam intactos.
  const re = /(`[^`]+`)|(\*\*[^*]+\*\*)|((?<![\p{L}\p{N}_])__[^_]+__(?![\p{L}\p{N}_]))|(\*[^*\s][^*]*\*)|((?<![\p{L}\p{N}_])_[^_\s][^_]*_(?![\p{L}\p{N}_]))/gu;
  let last = 0;
  for (let m = re.exec(text); m; m = re.exec(text)) {
    if (m.index > last) out.push({ t: 'text', v: text.slice(last, m.index) });
    const tok = m[0];
    if (m[1]) out.push({ t: 'code', v: tok.slice(1, -1) });
    else if (m[2] || m[3]) out.push({ t: 'b', v: tok.slice(2, -2) });
    else out.push({ t: 'i', v: tok.slice(1, -1) });
    last = m.index + tok.length;
  }
  if (last < text.length) out.push({ t: 'text', v: text.slice(last) });
  return out;
}

export function parseMarkdown(src: string): Block[] {
  const lines = src.replace(/\r\n?/g, '\n').split('\n');
  const blocks: Block[] = [];
  let para: string[] = [];
  const flush = (): void => {
    if (para.length) {
      blocks.push({ type: 'p', inlines: parseInline(para.join(' ')) });
      para = [];
    }
  };
  for (let i = 0; i < lines.length; i++) {
    const line = lines[i] ?? '';
    const trimmed = line.trim();
    if (trimmed.startsWith('```')) {
      flush();
      const code: string[] = [];
      i++;
      while (i < lines.length && !(lines[i] ?? '').trim().startsWith('```')) {
        code.push(lines[i] ?? '');
        i++;
      }
      blocks.push({ type: 'code', text: code.join('\n') });
      continue;
    }
    if (!trimmed) {
      flush();
      continue;
    }
    const h = /^(#{1,6})\s+(.*)$/.exec(trimmed);
    if (h) {
      flush();
      blocks.push({ type: 'h', level: Math.min(4, (h[1] ?? '#').length), inlines: parseInline((h[2] ?? '').replace(/\s#+$/, '')) });
      continue;
    }
    if (/^(-{3,}|\*{3,}|_{3,})$/.test(trimmed)) {
      flush();
      blocks.push({ type: 'hr' });
      continue;
    }
    if (trimmed.startsWith('>')) {
      flush();
      blocks.push({ type: 'quote', inlines: parseInline(trimmed.replace(/^>\s?/, '')) });
      continue;
    }
    const ul = /^[-*+]\s+(.*)$/.exec(trimmed);
    const ol = /^(\d+)[.)]\s+(.*)$/.exec(trimmed);
    if (ul || ol) {
      flush();
      const type = ul ? 'ul' : 'ol';
      const prev = blocks[blocks.length - 1];
      const content = parseInline((ul ? ul[1] : ol?.[2]) ?? '');
      if (prev && prev.type === type) prev.items.push(content);
      else blocks.push({ type, items: [content], start: ol ? Number(ol[1]) : 1 });
      continue;
    }
    // Continuação de item de lista (linha indentada logo após um item).
    const prev = blocks[blocks.length - 1];
    if (!para.length && /^\s{2,}/.test(line) && prev && (prev.type === 'ul' || prev.type === 'ol')) {
      const lastItem = prev.items[prev.items.length - 1];
      if (lastItem) lastItem.push({ t: 'text', v: ' ' }, ...parseInline(trimmed));
      continue;
    }
    para.push(trimmed);
  }
  flush();
  return blocks;
}
