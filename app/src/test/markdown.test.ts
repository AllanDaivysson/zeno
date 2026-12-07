import { describe, expect, it } from 'vitest';
import { parseInline, parseMarkdown } from '../lib/markdown';

describe('markdown', () => {
  it('inline: negrito, itálico e código', () => {
    expect(parseInline('a **b** _c_ `d`')).toEqual([
      { t: 'text', v: 'a ' },
      { t: 'b', v: 'b' },
      { t: 'text', v: ' ' },
      { t: 'i', v: 'c' },
      { t: 'text', v: ' ' },
      { t: 'code', v: 'd' }
    ]);
  });

  it('blocos: títulos, listas, código e parágrafos', () => {
    const blocks = parseMarkdown('## Título\nTexto um\ncontinua\n\n1. um\n2. dois\n\n- a\n- b\n\n```\n<script>x</script>\n```\n> nota\n---');
    expect(blocks.map((b) => b.type)).toEqual(['h', 'p', 'ol', 'ul', 'code', 'quote', 'hr']);
    const p = blocks[1];
    expect(p?.type === 'p' && p.inlines[0]?.v).toBe('Texto um continua');
    const ol = blocks[2];
    expect(ol?.type === 'ol' && ol.items.length).toBe(2);
    const code = blocks[4];
    expect(code?.type === 'code' && code.text).toBe('<script>x</script>');
  });

  it('não trata sublinhados dentro de palavras como itálico', () => {
    expect(parseInline('Tela azul IRQL_NOT_LESS_OR_EQUAL em amdkmdag_x.sys')).toEqual([{ t: 'text', v: 'Tela azul IRQL_NOT_LESS_OR_EQUAL em amdkmdag_x.sys' }]);
    expect(parseInline('código `DRIVER_POWER_STATE_FAILURE` e __forte__')).toEqual([
      { t: 'text', v: 'código ' },
      { t: 'code', v: 'DRIVER_POWER_STATE_FAILURE' },
      { t: 'text', v: ' e ' },
      { t: 'b', v: 'forte' }
    ]);
  });

  it('nunca gera HTML: tags viram texto', () => {
    const [b] = parseMarkdown('<img src=x onerror=alert(1)> **<b>oi</b>**');
    expect(b?.type).toBe('p');
    expect(b?.type === 'p' && b.inlines.map((i) => i.v).join('')).toBe('<img src=x onerror=alert(1)> <b>oi</b>');
  });

  it('lista numerada respeita o início', () => {
    const [b] = parseMarkdown('3. três\n4. quatro');
    expect(b?.type === 'ol' && b.start).toBe(3);
  });
});
