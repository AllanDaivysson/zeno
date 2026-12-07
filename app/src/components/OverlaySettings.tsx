// Configuração do overlay in-game (usada em Jogos e Ajustes).
import { Eye, EyeOff, Keyboard } from 'lucide-react';
import { useEffect, useState } from 'react';
import { errorMessage } from '../lib/client';
import { hotkeyFromEvent } from '../lib/format';
import { useApp } from '../state';
import type { OverlayItem, OverlayPosition, Settings } from '../types';
import { Badge, Btn, Card, ErrorBox, Loading, Switch, Waiting } from './ui';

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
