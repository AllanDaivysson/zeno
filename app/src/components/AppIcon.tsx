// Ícone de jogo/programa: imagem quando houver, senão a inicial do nome num quadrado colorido.
import { useEffect, useState } from 'react';
import { useApp } from '../state';
import type { GameArtInfo } from '../types';

const PALETTE = ['#5b8def', '#e0794e', '#4fb286', '#a46be0', '#d4a72c', '#e05c7a', '#3fb0c9'];

function hash(s: string): number {
  let h = 0;
  for (let i = 0; i < s.length; i++) h = (h * 31 + s.charCodeAt(i)) | 0;
  return Math.abs(h);
}

export function AppIcon({ src, name, size = 28 }: { src?: string | null; name: string; size?: number }) {
  const [broken, setBroken] = useState(false);
  if (src && !broken) {
    return <img className="app-icon" src={src} alt="" width={size} height={size} style={{ width: size, height: size }} onError={() => setBroken(true)} />;
  }
  const letter = (name.replace(/[^\p{L}\p{N}]/gu, '')[0] ?? '?').toUpperCase();
  return (
    <span className="app-icon app-icon-letter" aria-hidden="true" style={{ width: size, height: size, fontSize: size * 0.48, background: PALETTE[hash(name) % PALETTE.length] }}>
      {letter}
    </span>
  );
}

// Cache do processo do app: a arte não muda durante a execução.
const artCache = new Map<string, GameArtInfo | null>();
const pending = new Set<string>();
const listeners = new Set<() => void>();

/** Nome/ícone/arte dos jogos pelos nomes de processo (busca só os que faltam). */
export function useGameArt(processes: string[]): Map<string, GameArtInfo | null> {
  const { client, running } = useApp();
  const [, bump] = useState(0);
  const key = [...new Set(processes)].sort().join('|');
  useEffect(() => {
    const fn = (): void => bump((n) => n + 1);
    listeners.add(fn);
    return () => {
      listeners.delete(fn);
    };
  }, []);
  useEffect(() => {
    if (!running || !key) return;
    const missing = key.split('|').filter((p) => p && !artCache.has(p) && !pending.has(p));
    if (!missing.length) return;
    missing.forEach((p) => pending.add(p));
    client.request('games.art', { processes: missing }).then(
      (r) => {
        for (const p of missing) artCache.set(p, r.items.find((i) => i.process.toLowerCase() === p.toLowerCase()) ?? null);
        missing.forEach((p) => pending.delete(p));
        listeners.forEach((l) => l());
      },
      () => missing.forEach((p) => pending.delete(p))
    );
  }, [client, running, key]);
  return artCache;
}

/** Nome amigável do jogo: o da loja/executável, ou o processo sem ".exe". */
export function gameName(process: string, art: GameArtInfo | null | undefined): string {
  return art?.name ?? process.replace(/\.exe$/i, '');
}
