import { Fragment, useMemo } from 'react';
import { parseMarkdown, type Inline } from '../lib/markdown';

function Inlines({ items }: { items: Inline[] }) {
  return (
    <>
      {items.map((i, k) => {
        if (i.t === 'b') return <strong key={k}>{i.v}</strong>;
        if (i.t === 'i') return <em key={k}>{i.v}</em>;
        if (i.t === 'code') return <code key={k}>{i.v}</code>;
        return <Fragment key={k}>{i.v}</Fragment>;
      })}
    </>
  );
}

/** Renderiza markdown simples como elementos React (sem HTML bruto). */
export function Markdown({ source }: { source: string }) {
  const blocks = useMemo(() => parseMarkdown(source), [source]);
  return (
    <div className="md">
      {blocks.map((b, k) => {
        switch (b.type) {
          case 'h': {
            const Tag = (b.level <= 2 ? 'h2' : b.level === 3 ? 'h3' : 'h4') as 'h2' | 'h3' | 'h4';
            return (
              <Tag key={k}>
                <Inlines items={b.inlines} />
              </Tag>
            );
          }
          case 'p':
            return (
              <p key={k}>
                <Inlines items={b.inlines} />
              </p>
            );
          case 'quote':
            return (
              <blockquote key={k}>
                <Inlines items={b.inlines} />
              </blockquote>
            );
          case 'ul':
            return (
              <ul key={k}>
                {b.items.map((it, j) => (
                  <li key={j}>
                    <Inlines items={it} />
                  </li>
                ))}
              </ul>
            );
          case 'ol':
            return (
              <ol key={k} start={b.start}>
                {b.items.map((it, j) => (
                  <li key={j}>
                    <Inlines items={it} />
                  </li>
                ))}
              </ol>
            );
          case 'code':
            return (
              <pre key={k}>
                <code>{b.text}</code>
              </pre>
            );
          case 'hr':
            return <hr key={k} />;
        }
      })}
    </div>
  );
}
