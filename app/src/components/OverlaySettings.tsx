// Configuração do overlay in-game (usada em Jogos e Ajustes).
import { Eye, EyeOff, Keyboard, Palette, RotateCcw } from 'lucide-react';
import { useEffect, useRef, useState } from 'react';
import { DEFAULT_OVERLAY_STYLE, normalizeStyle, styleVars } from '../lib/overlayStyle';
import { errorMessage } from '../lib/client';
import { hotkeyFromEvent } from '../lib/format';
import { useApp } from '../state';
import type { OverlayItem, OverlayPosition, OverlayStyle, Settings } from '../types';
import { Badge, Btn, Card, ErrorBox, Loading, Segmented, Switch, Waiting } from './ui';

export const OVERLAY_ITEMS: { id: OverlayItem; label: string }[] = [
  { id: 'fps', label: 'FPS' },
  { id: 'frametime', label: 'Frametime' },
  { id: 'cpu', label: 'CPU' },
  { id: 'gpu', label: 'GPU' },
  { id: 'ram', label: 'RAM' },
  { id: 'vram', label: 'VRAM' },
  { id: 'temps', label: 'Temperaturas' },
  { id: 'clocks', label: 'Clocks' }
];

const POSITIONS: { id: OverlayPosition; label: string }[] = [
  { id: 'top-left', label: 'Superior esquerdo' },
  { id: 'top-right', label: 'Superior direito' },
  { id: 'bottom-left', label: 'Inferior esquerdo' },
  { id: 'bottom-right', label: 'Inferior direito' }
];

function HotkeyField({ value, onChange }: { value: string; onChange: (v: string) => void }) {
  const [recording, setRecording] = useState(false);
  useEffect(() => {
    if (!recording) return;
    const onKey = (e: KeyboardEvent): void => {
      e.preventDefault();
      e.stopPropagation();
      if (e.key === 'Escape') {
        setRecording(false);
        return;
      }
      const hk = hotkeyFromEvent(e);
      if (hk) {
        setRecording(false);
        onChange(hk);
      }
    };
    window.addEventListener('keydown', onKey, true);
    return () => window.removeEventListener('keydown', onKey, true);
  }, [recording, onChange]);
  return (
    <button type="button" className="hotkey" data-recording={recording} onClick={() => setRecording((r) => !r)} onBlur={() => setRecording(false)} aria-label="Atalho para mostrar o overlay; clique e pressione as teclas">
      {recording ? 'Pressione as teclas…' : value}
    </button>
  );
}

/** Prévia do overlay com o estilo escolhido, sobre um fundo que imita um jogo. */
function StylePreview({ style }: { style: OverlayStyle }) {
  return (
    <div className="ovp-scene" aria-hidden="true">
      <div className="ovp-panel" data-label={style.labelColor === 'auto' ? 'auto' : 'fixed'} style={styleVars(style)}>
        <div className="ovp-row ovp-fps">
          <span className="ovp-k k-fps">FPS</span>
          <span className="ovp-v">144</span>
          <span className="ovp-dim">1% 98 · 0,1% 71</span>
        </div>
        <div className="ovp-row">
          <span className="ovp-k k-cpu">CPU</span>
          <span className="ovp-v">
            54<span className="ovp-u">%</span> 68<span className="ovp-u">°C</span>
          </span>
        </div>
        <div className="ovp-row">
          <span className="ovp-k k-gpu">GPU</span>
          <span className="ovp-v">
            97<span className="ovp-u">%</span> 74<span className="ovp-u">°C</span>
          </span>
        </div>
      </div>
    </div>
  );
}

function ColorInput({ label, value, onChange, disabled }: { label: string; value: string; onChange: (v: string) => void; disabled?: boolean }) {
  return (
    <label className="color-input" title={label}>
      <input type="color" value={value.toLowerCase()} onChange={(e) => onChange(e.target.value.toUpperCase())} disabled={disabled} aria-label={label} />
      <span>{value.toUpperCase()}</span>
    </label>
  );
}

/** Cores, fundo e tamanho do overlay, com prévia. Salva 400 ms depois da última mudança. */
function OverlayAppearance({ saved, onSave }: { saved: OverlayStyle | null | undefined; onSave: (s: OverlayStyle) => Promise<void> }) {
  const [draft, setDraft] = useState<OverlayStyle>(() => normalizeStyle(saved));
  const timer = useRef<ReturnType<typeof setTimeout> | null>(null);
  const savedKey = JSON.stringify(normalizeStyle(saved));
  useEffect(() => {
    if (!timer.current) setDraft(JSON.parse(savedKey) as OverlayStyle);
  }, [savedKey]);
  useEffect(() => () => {
    if (timer.current) clearTimeout(timer.current);
  }, []);
  const change = (patch: Partial<OverlayStyle>): void => {
    setDraft((d) => {
      const next = { ...d, ...patch };
      if (timer.current) clearTimeout(timer.current);
      timer.current = setTimeout(() => {
        timer.current = null;
        void onSave(next);
      }, 400);
      return next;
    });
  };
  const noBg = draft.bgOpacity === 0;
  return (
    <div className="setting" style={{ display: 'block' }}>
      <div className="card-head" style={{ marginBottom: 10 }}>
        <div className="setting-title">
          <Palette size={14} style={{ verticalAlign: -2, marginRight: 6 }} />
          Aparência
        </div>
        <Btn small onClick={() => change(DEFAULT_OVERLAY_STYLE)}>
          <RotateCcw size={13} /> Restaurar padrão
        </Btn>
      </div>
      <div className="ov-appearance">
        <StylePreview style={draft} />
        <div className="ov-controls">
          <div className="ov-ctl">
            <span>Cor do texto</span>
            <ColorInput label="Cor do texto" value={draft.textColor} onChange={(textColor) => change({ textColor })} />
          </div>
          <div className="ov-ctl">
            <span>Rótulos</span>
            <div className="ov-ctl-inline">
              <Segmented
                label="Cor dos rótulos"
                value={draft.labelColor === 'auto' ? 'auto' : 'one'}
                options={[
                  { value: 'auto', label: 'Coloridos' },
                  { value: 'one', label: 'Uma cor' }
                ]}
                onChange={(v) => change({ labelColor: v === 'auto' ? 'auto' : '#7DFF8A' })}
              />
              {draft.labelColor !== 'auto' ? <ColorInput label="Cor dos rótulos" value={draft.labelColor} onChange={(labelColor) => change({ labelColor })} /> : null}
            </div>
          </div>
          <div className="ov-ctl">
            <span>Fundo</span>
            <div className="ov-ctl-inline">
              <Segmented
                label="Fundo do overlay"
                value={noBg ? 'none' : 'color'}
                options={[
                  { value: 'color', label: 'Com fundo' },
                  { value: 'none', label: 'Sem fundo' }
                ]}
                onChange={(v) => change({ bgOpacity: v === 'none' ? 0 : 62 })}
              />
              {!noBg ? <ColorInput label="Cor do fundo" value={draft.bgColor} onChange={(bgColor) => change({ bgColor })} /> : null}
            </div>
          </div>
          {!noBg ? (
            <label className="ov-ctl">
              <span>Opacidade do fundo: {draft.bgOpacity}%</span>
              <input type="range" min={5} max={100} step={1} value={draft.bgOpacity} onChange={(e) => change({ bgOpacity: Number(e.target.value) })} />
            </label>
          ) : null}
          <label className="ov-ctl">
            <span>Tamanho do texto: {draft.scale}%</span>
            <input type="range" min={80} max={160} step={5} value={draft.scale} onChange={(e) => change({ scale: Number(e.target.value) })} />
          </label>
          <div className="ov-ctl ov-ctl-row">
            <span>Contorno no texto {noBg ? '(recomendado sem fundo)' : ''}</span>
            <Switch label="Contorno no texto" checked={draft.shadow} onChange={(shadow) => change({ shadow })} />
          </div>
        </div>
      </div>
    </div>
  );
}

export function OverlaySettings({ compact }: { compact?: boolean }) {
  const { settings, settingsError, reloadSettings, saveSettings, toast, running, rtss, refreshRtss, overlayActive, host, hotkeyError } = useApp();
  const [busy, setBusy] = useState(false);
  /** Recusa do serviço ao salvar o atalho (`invalid_params` para combinações inválidas). */
  const [hotkeySaveError, setHotkeySaveError] = useState<string | null>(null);

  if (!settings) {
    return (
      <Card>
        <h2>Overlay no jogo</h2>
        {settingsError ? <ErrorBox message={settingsError} onRetry={reloadSettings} /> : running ? <Loading /> : <Waiting />}
      </Card>
    );
  }
  const ov = settings.overlay;

  const save = async (patch: Partial<Settings['overlay']>): Promise<void> => {
    setBusy(true);
    if (patch.hotkey !== undefined) setHotkeySaveError(null);
    try {
      await saveSettings({ overlay: { ...ov, ...patch } });
    } catch (e) {
      if (patch.hotkey !== undefined) setHotkeySaveError(`O atalho "${patch.hotkey}" não foi salvo: ${errorMessage(e)}`);
      else toast(errorMessage(e), true);
    } finally {
      setBusy(false);
    }
  };

  const toggleItem = (id: OverlayItem): void => {
    const items = ov.items.includes(id) ? ov.items.filter((i) => i !== id) : OVERLAY_ITEMS.map((i) => i.id).filter((i) => i === id || ov.items.includes(i));
    void save({ items });
  };

  const rtssBadge = !rtss ? (
    <Badge level="neutral">Status desconhecido</Badge>
  ) : !rtss.installed ? (
    <Badge level="neutral">RTSS não instalado</Badge>
  ) : rtss.running ? (
    <Badge level="good">RTSS em execução</Badge>
  ) : (
    <Badge level="warning">RTSS instalado, mas fechado</Badge>
  );

  return (
    <Card>
      <div className="card-head">
        <h2>Overlay no jogo</h2>
        <Btn small onClick={() => host.overlaySetActive(!overlayActive).catch((e: unknown) => toast(errorMessage(e), true))}>
          {overlayActive ? <EyeOff size={14} /> : <Eye size={14} />}
          {overlayActive ? 'Ocultar overlay' : 'Mostrar overlay'}
        </Btn>
      </div>
      <div className="setting">
        <div className="setting-text">
          <div className="setting-title">
            <Keyboard size={14} style={{ verticalAlign: -2, marginRight: 6 }} />
            Atalho
          </div>
          <div className="help">Mostra/oculta o overlay de qualquer lugar. Ao mostrar, a captura de FPS começa sozinha.</div>
        </div>
        <HotkeyField value={ov.hotkey} onChange={(hotkey) => void save({ hotkey })} />
      </div>
      {hotkeySaveError || hotkeyError ? (
        <div id="hotkey-error" className="help" role="alert" style={{ color: 'var(--error-ink)', marginTop: -4, marginBottom: 8 }}>
          {hotkeySaveError ?? hotkeyError} Escolha outra combinação.
        </div>
      ) : null}
      <div className="setting">
        <div className="setting-text">
          <div className="setting-title">Posição</div>
          <div className="help">{POSITIONS.find((p) => p.id === ov.position)?.label} do monitor principal.</div>
        </div>
        <div className="corner-pick" role="group" aria-label="Posição do overlay">
          {POSITIONS.map((p) => (
            <button key={p.id} type="button" data-pos={p.id} aria-pressed={ov.position === p.id} aria-label={p.label} title={p.label} onClick={() => void save({ position: p.id })} disabled={busy} />
          ))}
        </div>
      </div>
      <div className="setting" style={{ display: 'block' }}>
        <div className="setting-title" style={{ marginBottom: 8 }}>
          Itens exibidos
        </div>
        <div className="chips">
          {OVERLAY_ITEMS.map((i) => (
            <button key={i.id} type="button" className="chip" aria-pressed={ov.items.includes(i.id)} onClick={() => toggleItem(i.id)} disabled={busy}>
              {i.label}
            </button>
          ))}
        </div>
      </div>
      {!compact ? <OverlayAppearance saved={ov.style} onSave={(style) => save({ style })} /> : null}
      <div className="setting">
        <div className="setting-text">
          <div className="setting-title">Usar o RivaTuner (RTSS)</div>
          <div className="help">
            {compact ? 'Funciona também em jogos em tela cheia exclusiva.' : 'O OSD do RTSS aparece também em jogos em tela cheia exclusiva, onde janelas comuns ficam escondidas.'}{' '}
            {rtssBadge}{' '}
            <button type="button" className="btn small" onClick={refreshRtss}>
              Verificar
            </button>
          </div>
        </div>
        <Switch label="Usar o RTSS" checked={ov.useRtss} onChange={(useRtss) => void save({ useRtss })} disabled={busy} />
      </div>
      {ov.useRtss && rtss && !rtss.running ? <div className="note">Com o RTSS fechado, o Zeno usa a própria janela de overlay.</div> : null}
    </Card>
  );
}
