import { AlertTriangle, CheckCircle2, Cpu, Download, HardDrive, MonitorCog, Network, Package, ScanSearch, Speaker, XCircle } from 'lucide-react';
import { useEffect, useMemo, useState, type ReactNode } from 'react';
import { GpuCard } from '../components/GpuCard';
import { Badge, Btn, Card, Empty, ErrorBox, LOOKS, PIcon, Pill, UHead, Waiting } from '../components/ui';
import { ServiceError, errorMessage } from '../lib/client';
import * as f from '../lib/format';
import { useApp } from '../state';
import type { DriverCategory, DriverDevice, DriverInstallResult, DriverUpdate, DriversProgress } from '../types';

const CATEGORIES: { id: DriverCategory; label: string; icon: ReactNode; look: { color: string; tint: string } }[] = [
  { id: 'gpu', label: 'Placa de vídeo', icon: <MonitorCog />, look: LOOKS.gpu },
  { id: 'network', label: 'Rede', icon: <Network />, look: LOOKS.net },
  { id: 'chipset', label: 'Chipset e sistema', icon: <Cpu />, look: LOOKS.cpu },
  { id: 'audio', label: 'Áudio', icon: <Speaker />, look: LOOKS.ram },
  { id: 'storage', label: 'Armazenamento', icon: <HardDrive />, look: LOOKS.disk },
  { id: 'other', label: 'Outros', icon: <Package />, look: LOOKS.accent }
];

const STATUS: Record<DriverDevice['status'], { level: 'good' | 'warning' | 'neutral'; label: string }> = {
  up_to_date: { level: 'good', label: 'Atualizado' },
  update_available: { level: 'warning', label: 'Atualização disponível' },
  unknown: { level: 'neutral', label: 'Não verificado' }
};

const SOURCE: Record<DriverUpdate['source'], string> = {
  windows_update: 'Windows Update',
  winget: 'Fabricante (winget)'
};

/** Tamanho do download: pacotes de driver pequenos (KB) não devem aparecer como "0 MB". */
const size = (mb: number): string => (mb > 0 && mb < 1 ? 'menos de 1 MB' : f.mb(mb));

function ProgressBox({ progress, title }: { progress: DriversProgress | null; title: string }) {
  const pct = progress ? f.clamp(progress.percent, 0, 100) : null;
  return (
    <div>
      <div className="row between">
        <b>{title}</b>
        <span className="sub">{pct != null ? `${Math.round(pct)}%` : ''}</span>
      </div>
      <div className={`progress${pct == null ? ' indeterminate' : ''}`} role="progressbar" aria-valuemin={0} aria-valuemax={100} aria-valuenow={pct ?? undefined}>
        <i style={{ width: `${pct ?? 0}%` }} />
      </div>
      <div className="sub">{progress?.message ?? 'Preparando…'}</div>
    </div>
  );
}

function InstallModal({
  updates,
  onClose,
  onDone
}: {
  updates: { device: DriverDevice; update: DriverUpdate }[];
  onClose: () => void;
  onDone: (results: DriverInstallResult[]) => void;
}) {
  const { client } = useApp();
  const [restorePoint, setRestorePoint] = useState(true);
  const [phase, setPhase] = useState<'confirm' | 'installing' | 'done'>('confirm');
  const [progress, setProgress] = useState<DriversProgress | null>(null);
  const [results, setResults] = useState<DriverInstallResult[] | null>(null);
  const [error, setError] = useState<string | null>(null);
  /** O serviço abortou porque o ponto de restauração falhou (nada foi instalado). */
  const [restoreFailed, setRestoreFailed] = useState(false);

  useEffect(() => client.subscribe('drivers.progress', setProgress), [client]);

  useEffect(() => {
    const onKey = (e: KeyboardEvent): void => {
      if (e.key === 'Escape' && phase !== 'installing') onClose();
    };
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  }, [phase, onClose]);

  const install = async (createRestorePoint: boolean): Promise<void> => {
    setPhase('installing');
    setError(null);
    setRestoreFailed(false);
    setResults(null);
    setProgress(null);
    try {
      const r = await client.request('drivers.install', { updateIds: updates.map((u) => u.update.updateId), createRestorePoint, ...(createRestorePoint ? {} : { withoutRestorePoint: true }), confirmed: true });
      setResults(r.results);
      onDone(r.results);
    } catch (e) {
      const rpFailed = e instanceof ServiceError && e.code === 'restore_point_failed';
      // A mensagem do serviço sugere desmarcar a opção; aqui há um botão para isso.
      setError(rpFailed ? errorMessage(e).replace(/\s*Para instalar mesmo assim[^]*$/, '') : errorMessage(e));
      setRestoreFailed(rpFailed);
    }
    setPhase('done');
  };

  const titleOf = (id: string): string => updates.find((u) => u.update.updateId === id)?.update.title ?? id;
  const reboot = results?.some((r) => r.rebootRequired);

  return (
    <div className="modal-back" role="presentation" onClick={(e) => e.target === e.currentTarget && phase !== 'installing' && onClose()}>
      <div className="modal" role="dialog" aria-modal="true" aria-labelledby="install-title">
        {phase === 'confirm' ? (
          <>
            <h2 id="install-title">Instalar {updates.length} atualização(ões)?</h2>
            <div className="stack" style={{ gap: 8 }}>
              {updates.map(({ device, update }) => (
                <div className="update" key={update.updateId}>
                  <div className="grow">
                    <div className="u-title" title={update.title}>
                      {update.title}
                    </div>
                    <div className="u-sub">
                      {device.deviceName} · {SOURCE[update.source]}
                      {update.version ? ` · versão ${update.version}` : ''}
                      {update.sizeMb != null ? ` · ${size(update.sizeMb)}` : ''}
                    </div>
                  </div>
                </div>
              ))}
            </div>
            <div className="mt">
              <label className="check">
                <input type="checkbox" checked={restorePoint} onChange={(e) => setRestorePoint(e.target.checked)} />
                Criar ponto de restauração (recomendado)
              </label>
              <p className="help" style={{ marginTop: 6 }}>
                Se algo der errado, você pode voltar o Windows para o estado de antes. Pode falhar se a Proteção do Sistema estiver desligada ou se já houve um ponto nas últimas 24 horas.
              </p>
            </div>
            <div className="modal-foot">
              <Btn onClick={onClose}>Cancelar</Btn>
              <Btn variant="primary" onClick={() => void install(restorePoint)} autoFocus>
                <Download size={14} /> Instalar
              </Btn>
            </div>
          </>
        ) : phase === 'installing' ? (
          <>
            <h2 id="install-title">Instalando…</h2>
            <ProgressBox progress={progress} title={progress?.stage === 'restore_point' ? 'Criando ponto de restauração' : 'Instalando atualizações'} />
            <p className="help mt">Não desligue o PC. Pode levar vários minutos; a tela pode piscar quando o driver de vídeo for trocado.</p>
          </>
        ) : (
          <>
            <h2 id="install-title">{restoreFailed ? 'Ponto de restauração não criado' : 'Resultado'}</h2>
            {error ? <ErrorBox message={error} /> : null}
            {restoreFailed ? <p className="help">Nada foi instalado. Você pode continuar sem o ponto de restauração ou cancelar e ativar a Proteção do Sistema do Windows antes.</p> : null}
            {results?.map((r) => (
              <div className="result" key={r.updateId}>
                {r.ok ? <CheckCircle2 size={18} className="ok-ink" /> : <XCircle size={18} className="err-ink" />}
                <div>
                  <b>{titleOf(r.updateId)}</b>
                  <div className="sub">{r.message || (r.ok ? 'Instalado.' : 'Falhou.')}</div>
                </div>
              </div>
            ))}
            {reboot ? (
              <div className="banner mt" style={{ marginBottom: 0 }}>
                <AlertTriangle size={18} />
                <div>
                  <b>Reinicie o computador</b>
                  Uma ou mais atualizações só terminam de ser aplicadas depois de reiniciar o Windows.
                </div>
              </div>
            ) : null}
            <div className="modal-foot">
              {restoreFailed ? (
                <>
                  <Btn onClick={onClose}>Cancelar</Btn>
                  <Btn variant="primary" onClick={() => void install(false)} autoFocus>
                    <Download size={14} /> Continuar sem ponto de restauração
                  </Btn>
                </>
              ) : (
                <Btn variant="primary" onClick={onClose} autoFocus>
                  Fechar
                </Btn>
              )}
            </div>
          </>
        )}
      </div>
    </div>
  );
}

function DeviceRow({ d, selected, onToggle }: { d: DriverDevice; selected: Set<string>; onToggle: (id: string) => void }) {
  const st = STATUS[d.status];
  return (
    <div className="device">
      <div className="device-head">
        <div style={{ minWidth: 0 }}>
          <div className="device-name">{d.deviceName}</div>
          <div className="device-meta">
            {d.manufacturer || 'Fabricante desconhecido'} · versão instalada {d.installedVersion || '—'}
            {d.installedDate ? ` · de ${f.dateOnly(d.installedDate)}` : ''}
          </div>
        </div>
        <Badge level={st.level}>{st.label}</Badge>
      </div>
      {d.notes ? <div className="help">{d.notes}</div> : null}
      {d.updates.map((u) => (
        <label className="update" key={u.updateId} style={{ cursor: 'pointer' }}>
          <input type="checkbox" checked={selected.has(u.updateId)} onChange={() => onToggle(u.updateId)} style={{ accentColor: 'var(--accent)', width: 16, height: 16 }} />
          <div className="grow">
            <div className="u-title" title={u.title}>
              {u.title}
            </div>
            <div className="u-sub">
              {SOURCE[u.source]}
              {u.version ? ` · versão ${u.version}` : ''}
              {u.sizeMb != null ? ` · ${size(u.sizeMb)}` : ''}
            </div>
          </div>
          {u.recommended ? <Badge level="accent">Recomendado</Badge> : u.source === 'winget' ? <Badge level="neutral">Opcional</Badge> : null}
        </label>
      ))}
    </div>
  );
}

export function Drivers() {
  const { running, driversScan, setDriversScan, driversScanning: scanning, driversProgress: progress, driversError: error, scanDrivers } = useApp();
  const [selected, setSelected] = useState<Set<string>>(() => new Set((driversScan?.devices ?? []).flatMap((d) => d.updates.filter((u) => u.recommended).map((u) => u.updateId))));
  /** Itens fixados ao abrir o modal (a seleção muda quando a instalação termina). */
  const [modal, setModal] = useState<{ device: DriverDevice; update: DriverUpdate }[] | null>(null);

  const scan = async (): Promise<void> => {
    const r = await scanDrivers();
    if (r) setSelected(new Set(r.devices.flatMap((d) => d.updates.filter((u) => u.recommended).map((u) => u.updateId))));
  };

  const devices = driversScan?.devices;
  const all = useMemo(() => (devices ?? []).flatMap((device) => device.updates.map((update) => ({ device, update }))), [devices]);
  const chosen = all.filter((u) => selected.has(u.update.updateId));
  const toggle = (id: string): void =>
    setSelected((s) => {
      const n = new Set(s);
      if (n.has(id)) n.delete(id);
      else n.add(id);
      return n;
    });
  const withUpdates = devices?.filter((d) => d.status === 'update_available').length ?? 0;

  return (
    <>
      <div className="page-head">
        <div>
          <h1>Drivers</h1>
          <div className="sub">
            {driversScan ? `Última análise ${f.timeAgo(driversScan.scannedAt)} · ${f.dateTime(driversScan.scannedAt)}` : 'Procura atualizações no Windows Update e nos pacotes oficiais dos fabricantes.'}
          </div>
        </div>
        <div className="actions">
          <Pill primary icon={<ScanSearch size={16} />} onClick={scan} busy={scanning} disabled={!running || scanning}>
            {scanning ? 'Analisando…' : driversScan ? 'Analisar de novo' : 'Analisar meu PC'}
          </Pill>
        </div>
      </div>

      <GpuCard />

      {scanning ? (
        <Card style={{ marginBottom: 16 }}>
          <ProgressBox progress={progress} title="Analisando drivers" />
          <p className="help" style={{ marginTop: 8 }}>
            A busca no Windows Update costuma levar de 30 segundos a 1 minuto e meio.
          </p>
        </Card>
      ) : null}
      {error ? (
        <div style={{ marginBottom: 16 }}>
          <ErrorBox message={error} onRetry={scan} />
        </div>
      ) : null}

      {!devices ? (
        !scanning && !error ? (
          <Card>
            {running ? (
              <Empty icon={<ScanSearch />} title="Nenhuma análise feita ainda">
                Clique em <b>Analisar meu PC</b> para listar os drivers de vídeo, rede, chipset, áudio e armazenamento e ver o que pode ser atualizado.
                <br />
                Nada é instalado sem a sua confirmação.
              </Empty>
            ) : (
              <Waiting />
            )}
          </Card>
        ) : null
      ) : devices.length === 0 ? (
        <Card>
          <Empty icon={<Package />} title="Nenhum dispositivo encontrado">
            O Windows não informou drivers nas categorias analisadas.
          </Empty>
        </Card>
      ) : (
        <>
          <div className="row" style={{ marginBottom: 14 }}>
            {withUpdates ? <Badge level="warning">{withUpdates} dispositivo(s) com atualização</Badge> : <Badge level="good">Tudo atualizado</Badge>}
            <span className="sub">{devices.length} dispositivo(s) analisado(s)</span>
          </div>
          <div className="grid two">
            {CATEGORIES.map((cat) => {
              const list = devices.filter((d) => d.category === cat.id);
              if (!list.length) return null;
              const pending = list.filter((d) => d.status === 'update_available').length;
              return (
                <Card key={cat.id} className="u-card">
                  <UHead icon={<PIcon icon={cat.icon} look={cat.look} />} title={cat.label} sub={pending ? `${pending} com atualização` : `${list.length} dispositivo(s)`} />
                  {list.map((d, i) => (
                    <DeviceRow key={`${i}:${d.hardwareId}:${d.deviceName}`} d={d} selected={selected} onToggle={toggle} />
                  ))}
                </Card>
              );
            })}
          </div>
          {all.length ? (
            <div className="sticky-bar">
              <span>
                <b>{chosen.length}</b> de {all.length} atualização(ões) selecionada(s)
              </span>
              <Pill primary icon={<Download size={16} />} disabled={!chosen.length || !running} onClick={() => setModal(chosen)}>
                Instalar selecionados
              </Pill>
            </div>
          ) : null}
        </>
      )}

      {modal ? (
        <InstallModal
          updates={modal}
          onClose={() => setModal(null)}
          onDone={(results) => {
            if (driversScan) setDriversScan({ ...driversScan, lastInstall: results });
            setSelected((s) => {
              const n = new Set(s);
              for (const r of results) if (r.ok) n.delete(r.updateId);
              return n;
            });
          }}
        />
      ) : null}
      {driversScan?.lastInstall && !modal ? (
        <p className="note">Depois de instalar, clique em “Analisar de novo” para confirmar as versões novas.</p>
      ) : null}
    </>
  );
}
