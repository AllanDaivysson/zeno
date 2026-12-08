// Drivers → card "Placa de vídeo": versão atual, trocar versão e limpeza completa com DDU.
import { AlertTriangle, CheckCircle2, Download, ExternalLink, MonitorCog, Power, RotateCw, Trash2, XCircle } from 'lucide-react';
import { useEffect, useMemo, useState } from 'react';
import { ServiceError, errorMessage } from '../lib/client';
import * as f from '../lib/format';
import { isInstalled, latestId, sortGpuVersions } from '../lib/v2';
import { useApp, useServiceData } from '../state';
import type { DduAfterwards, DduStatus, DriversProgress, GpuDriverVersion, GpuInstallResult, GpuVersions } from '../types';
import { Modal, ProgressBox } from './Modal';
import { Badge, Btn, Card, ErrorBox, LOOKS, Loading, PIcon, Pill, UHead } from './ui';

const VENDOR_LABEL: Record<string, string> = { amd: 'AMD', nvidia: 'NVIDIA', intel: 'Intel', other: 'Outro fabricante' };

/** Tira a frase do serviço que manda desmarcar a opção (aqui há um botão para isso). */
const restoreMsg = (e: unknown): string => errorMessage(e).replace(/\s*Para instalar mesmo assim[^]*$/, '');

function useOpenUrl(): (url: string) => void {
  const { host, toast } = useApp();
  return (url) => {
    host.openUrl(url).catch((e: unknown) => toast(errorMessage(e), true));
  };
}

function VersionBadges({ v, latest, installed }: { v: GpuDriverVersion; latest: string | null; installed: string }) {
  return (
    <span className="badges">
      {isInstalled(v, installed) ? <Badge level="good">Instalada</Badge> : null}
      {v.id === latest ? <Badge level="accent">Mais recente</Badge> : null}
      {v.source === 'local' ? <Badge level="neutral">Já usada neste PC</Badge> : null}
      {!v.installable ? <Badge level="warning">Abre site oficial</Badge> : null}
    </span>
  );
}

function VersionsModal({ data, onClose: close }: { data: GpuVersions; onClose: (changed: boolean) => void }) {
  const { client } = useApp();
  const openUrl = useOpenUrl();
  const versions = useMemo(() => sortGpuVersions(data.versions), [data.versions]);
  const latest = useMemo(() => latestId(data.versions), [data.versions]);
  const [chosen, setChosen] = useState<GpuDriverVersion | null>(null);
  const [phase, setPhase] = useState<'list' | 'confirm' | 'installing' | 'done'>('list');
  const [restorePoint, setRestorePoint] = useState(true);
  const [progress, setProgress] = useState<DriversProgress | null>(null);
  const [result, setResult] = useState<GpuInstallResult | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [restoreFailed, setRestoreFailed] = useState(false);
  const onClose = (): void => close(result?.ok === true);

  useEffect(() => client.subscribe('drivers.progress', setProgress), [client]);

  const install = async (createRestorePoint: boolean): Promise<void> => {
    if (!chosen) return;
    setPhase('installing');
    setProgress(null);
    setError(null);
    setResult(null);
    setRestoreFailed(false);
    try {
      setResult(await client.request('gpu.installVersion', { id: chosen.id, createRestorePoint, ...(createRestorePoint ? {} : { withoutRestorePoint: true }), confirmed: true }));
    } catch (e) {
      const rp = e instanceof ServiceError && e.code === 'restore_point_failed';
      setRestoreFailed(rp);
      setError(rp ? restoreMsg(e) : errorMessage(e));
    }
    setPhase('done');
  };

  if (phase === 'list') {
    return (
      <Modal title="Trocar versão do driver de vídeo" onClose={onClose} wide>
        <p className="help" style={{ marginTop: 0 }}>
          {data.gpu.name} · instalada: <b>{data.gpu.installedVersion || '—'}</b>. Escolha uma versão; nada é instalado antes da confirmação.
        </p>
        {data.vendorError ? (
          <div className="callout warn" style={{ marginBottom: 10 }}>
            <AlertTriangle size={16} />
            <div>{data.vendorError}</div>
          </div>
        ) : null}
        {versions.length === 0 ? (
          <div className="empty">
            <b>Nenhuma versão encontrada</b>
            <div>Não há outros pacotes de driver de vídeo neste PC e a lista do fabricante não respondeu.</div>
          </div>
        ) : (
          <div className="version-list" role="radiogroup" aria-label="Versões disponíveis">
            {versions.map((v) => {
              const inst = isInstalled(v, data.gpu.installedVersion);
              return (
                <label key={v.id} className={`version${chosen?.id === v.id ? ' selected' : ''}`}>
                  <input type="radio" name="gpu-version" checked={chosen?.id === v.id} disabled={inst} onChange={() => setChosen(v)} />
                  <div className="grow">
                    <div className="row" style={{ gap: 8 }}>
                      <b>{v.version}</b>
                      <VersionBadges v={v} latest={latest} installed={data.gpu.installedVersion} />
                    </div>
                    <div className="u-sub">
                      {v.wddmVersion ? `WDDM ${v.wddmVersion} · ` : ''}
                      {v.releaseDate ? `lançada em ${f.dateOnly(v.releaseDate)}` : 'data —'} · {v.source === 'local' ? 'pacote neste PC' : 'site do fabricante'}
                    </div>
                    {v.notes ? <div className="u-sub">{v.notes}</div> : null}
                  </div>
                  {v.url ? (
                    <Btn small onClick={() => openUrl(v.url ?? '')} aria-label={`Abrir página oficial da versão ${v.version}`}>
                      <ExternalLink size={13} /> {v.installable ? 'Notas' : 'Abrir site'}
                    </Btn>
                  ) : null}
                </label>
              );
            })}
          </div>
        )}
        <div className="modal-foot">
          <Btn onClick={onClose}>Fechar</Btn>
          {chosen && !chosen.installable ? (
            <Btn variant="primary" disabled={!chosen.url} onClick={() => openUrl(chosen.url ?? '')}>
              <ExternalLink size={14} /> Abrir site oficial
            </Btn>
          ) : (
            <Btn variant="primary" disabled={!chosen} onClick={() => setPhase('confirm')}>
              Continuar
            </Btn>
          )}
        </div>
      </Modal>
    );
  }

  if (phase === 'confirm' && chosen) {
    return (
      <Modal title={`Instalar a versão ${chosen.version}?`} onClose={() => setPhase('list')}>
        <div className="confirm-body">
          <p>O que vai acontecer:</p>
          <ul>
            <li>
              O driver atual (<b>{data.gpu.installedVersion || '—'}</b>) será trocado pela versão <b>{chosen.version}</b>
              {chosen.source === 'vendor' ? ', baixada do site oficial do fabricante' : ', que já está guardada neste PC'}.
            </li>
            <li>A tela pode piscar ou ficar preta por alguns segundos durante a troca.</li>
            <li>Pode ser preciso reiniciar o computador no final.</li>
          </ul>
        </div>
        <label className="check mt">
          <input type="checkbox" checked={restorePoint} onChange={(e) => setRestorePoint(e.target.checked)} />
          Criar ponto de restauração antes (recomendado)
        </label>
        <p className="help" style={{ marginTop: 6 }}>
          Para desfazer, você pode voltar para a versão anterior por esta mesma lista ou pelo ponto de restauração do Windows.
        </p>
        <div className="modal-foot">
          <Btn onClick={() => setPhase('list')}>Voltar</Btn>
          <Btn variant="primary" onClick={() => void install(restorePoint)} autoFocus>
            <Download size={14} /> Instalar esta versão
          </Btn>
        </div>
      </Modal>
    );
  }

  if (phase === 'installing') {
    return (
      <Modal title="Instalando o driver de vídeo…" onClose={onClose} closable={false}>
        <ProgressBox progress={progress} title={progress?.stage === 'restore_point' ? 'Criando ponto de restauração' : 'Trocando o driver'} />
        <p className="help mt">Não desligue o PC. A tela pode piscar quando o driver for trocado.</p>
      </Modal>
    );
  }

  return (
    <Modal title={restoreFailed ? 'Ponto de restauração não criado' : 'Resultado'} onClose={onClose}>
      {error ? <ErrorBox message={error} /> : null}
      {restoreFailed ? <p className="help">Nada foi instalado. Você pode continuar sem o ponto de restauração ou cancelar.</p> : null}
      {result ? (
        <div className="result">
          {result.ok ? <CheckCircle2 size={18} className="ok-ink" /> : <XCircle size={18} className="err-ink" />}
          <div>
            <b>{result.ok ? `Versão ${chosen?.version ?? ''} instalada` : 'A instalação falhou'}</b>
            <div className="sub">{result.message || '—'}</div>
          </div>
        </div>
      ) : null}
      {result?.rebootRequired ? (
        <div className="banner mt" style={{ marginBottom: 0 }}>
          <AlertTriangle size={18} />
          <div>
            <b>Reinicie o computador</b>A troca do driver só termina depois de reiniciar o Windows.
          </div>
        </div>
      ) : null}
      <div className="modal-foot">
        {restoreFailed ? (
          <>
            <Btn onClick={onClose}>Cancelar</Btn>
            <Btn variant="primary" onClick={() => void install(false)} autoFocus>
              Continuar sem ponto de restauração
            </Btn>
          </>
        ) : (
          <Btn variant="primary" onClick={onClose} autoFocus>
            Fechar
          </Btn>
        )}
      </div>
    </Modal>
  );
}

const DDU_STEPS = ['Entender', 'Baixar o DDU', 'Depois da limpeza', 'Confirmar'];

function DduWizard({ data, onClose }: { data: GpuVersions; onClose: () => void }) {
  const { client } = useApp();
  const [step, setStep] = useState(0);
  const ddu = useServiceData((c) => c.request('gpu.ddu.status'), []);
  const [dduState, setDduState] = useState<DduStatus | null>(null);
  const [preparing, setPreparing] = useState(false);
  const [prepError, setPrepError] = useState<string | null>(null);
  const [progress, setProgress] = useState<DriversProgress | null>(null);
  const [afterwards, setAfterwards] = useState<DduAfterwards>('installLatest');
  const installable = useMemo(() => sortGpuVersions(data.versions).filter((v) => v.installable), [data.versions]);
  const [versionId, setVersionId] = useState<string>('');
  const [restorePoint, setRestorePoint] = useState(true);
  const [saved, setSaved] = useState(false);
  const [running, setRunning] = useState(false);
  const [runError, setRunError] = useState<string | null>(null);
  const [restoreFailed, setRestoreFailed] = useState(false);
  const [restarting, setRestarting] = useState<string | null>(null);

  const status = dduState ?? ddu.data ?? null;
  const vendor = data.gpu.vendor;
  const supported = vendor === 'amd' || vendor === 'nvidia' || vendor === 'intel';

  useEffect(() => client.subscribe('drivers.progress', setProgress), [client]);
  useEffect(() => {
    if (!versionId && installable[0]) setVersionId(installable[0].id);
  }, [installable, versionId]);
  // Sem versão que o Zeno instale sozinho, "instalar a mais recente" não está disponível.
  useEffect(() => {
    if (!installable.length && afterwards !== 'none') setAfterwards('none');
  }, [installable.length, afterwards]);

  const prepare = async (): Promise<void> => {
    setPreparing(true);
    setPrepError(null);
    setProgress(null);
    try {
      setDduState(await client.request('gpu.ddu.prepare'));
    } catch (e) {
      setPrepError(errorMessage(e));
    } finally {
      setPreparing(false);
    }
  };

  const run = async (createRestorePoint: boolean): Promise<void> => {
    if (vendor !== 'amd' && vendor !== 'nvidia' && vendor !== 'intel') return;
    setRunning(true);
    setRunError(null);
    setRestoreFailed(false);
    setProgress(null);
    try {
      const r = await client.request('gpu.ddu.run', {
        vendor,
        afterwards,
        ...(afterwards === 'installVersion' ? { versionId } : {}),
        createRestorePoint,
        ...(createRestorePoint ? {} : { withoutRestorePoint: true }),
        restartNow: true,
        confirmed: true
      });
      if (!r.ok) throw new Error(r.message || 'Não foi possível preparar a limpeza.');
      setRestarting(r.message || 'Tudo pronto. O Windows vai reiniciar em Modo Seguro em instantes.');
    } catch (e) {
      const rp = e instanceof ServiceError && e.code === 'restore_point_failed';
      setRestoreFailed(rp);
      setRunError(rp ? restoreMsg(e) : errorMessage(e));
    } finally {
      setRunning(false);
    }
  };

  const chosenVersion = installable.find((v) => v.id === versionId);
  const afterText =
    afterwards === 'none'
      ? 'Nenhum driver será instalado depois: o Windows usa o vídeo básico (resolução baixa) até você instalar um.'
      : afterwards === 'installLatest'
        ? `Depois da limpeza, o Zeno instala a versão mais recente${installable[0] ? ` (${installable[0].version})` : ''}.`
        : `Depois da limpeza, o Zeno instala a versão ${chosenVersion?.version ?? '—'}.`;

  if (restarting) {
    return (
      <Modal title="Reiniciando…" onClose={onClose} closable={false}>
        <div className="callout">
          <Power size={16} />
          <div>
            {restarting}
            <br />O PC vai reiniciar duas vezes (Modo Seguro e depois o Windows normal). Ao voltar, o Zeno mostra uma notificação com o resultado.
          </div>
        </div>
      </Modal>
    );
  }

  return (
    <Modal title="Remover driver de vídeo (limpeza completa)" onClose={onClose} closable={!running && !preparing} wide>
      <ol className="stepper" aria-label="Etapas">
        {DDU_STEPS.map((s, i) => (
          <li key={s} aria-current={i === step ? 'step' : undefined} data-done={i < step ? 'true' : undefined}>
            <span>{i + 1}</span>
            {s}
          </li>
        ))}
      </ol>

      {step === 0 ? (
        <div className="confirm-body">
          <p>
            Remove totalmente o driver da <b>{data.gpu.name}</b> com o <b>Display Driver Uninstaller (DDU)</b>, ferramenta gratuita e conhecida para resolver telas pretas, travamentos e restos de drivers antigos.
          </p>
          <p>O que vai acontecer:</p>
          <ol>
            <li>O Zeno baixa o DDU do site oficial (Wagnardsoft) e confere a assinatura.</li>
            <li>Cria um ponto de restauração e pausa temporariamente os drivers pelo Windows Update.</li>
            <li>
              O PC <b>reinicia em Modo Seguro</b>, o DDU remove o driver e o PC reinicia de novo no Windows normal.
            </li>
            <li>Se você escolher, o Zeno instala um driver novo e reativa o Windows Update de drivers.</li>
          </ol>
          <p className="help">Tempo estimado: 10 a 20 minutos. Durante esse tempo a tela pode ficar em resolução baixa. Salve seus arquivos antes.</p>
          {!supported ? <ErrorBox message="O DDU só limpa drivers de vídeo AMD, NVIDIA ou Intel; a placa deste PC não foi identificada como de nenhum deles." /> : null}
        </div>
      ) : null}

      {step === 1 ? (
        <div className="stack" style={{ gap: 12 }}>
          {ddu.error && !dduState ? <ErrorBox message={ddu.error} onRetry={ddu.reload} /> : null}
          {!status && !ddu.error ? <Loading text="Verificando se o DDU já foi baixado…" /> : null}
          {status?.downloaded ? (
            <div className="callout good">
              <CheckCircle2 size={16} />
              <div>
                DDU {status.version ?? ''} pronto para uso{status.path ? <span className="help"> · {status.path}</span> : null}.
              </div>
            </div>
          ) : status ? (
            <p className="help" style={{ margin: 0 }}>
              O DDU ainda não foi baixado. O download vem do site oficial e tem poucos MB; ele não é incluído no instalador do Zeno.
            </p>
          ) : null}
          {preparing ? <ProgressBox progress={progress} title="Baixando o DDU" /> : null}
          {prepError ? <ErrorBox message={prepError} onRetry={() => void prepare()} /> : null}
          {status && !preparing ? (
            <div>
              <Btn variant={status.downloaded ? undefined : 'primary'} onClick={() => void prepare()}>
                {status.downloaded ? <RotateCw size={14} /> : <Download size={14} />} {status.downloaded ? 'Baixar a versão mais nova' : 'Baixar o DDU'}
              </Btn>
            </div>
          ) : null}
        </div>
      ) : null}

      {step === 2 ? (
        <div className="stack" style={{ gap: 10 }}>
          <p className="help" style={{ margin: 0 }}>
            O que fazer depois da limpeza?
          </p>
          <div className="version-list" role="radiogroup" aria-label="Depois da limpeza">
            <label className={`version${afterwards === 'installLatest' ? ' selected' : ''}`}>
              <input type="radio" name="after" checked={afterwards === 'installLatest'} disabled={!installable.length} onChange={() => setAfterwards('installLatest')} />
              <div className="grow">
                <b>Instalar a versão mais recente</b>
                <div className="u-sub">{installable[0] ? `${installable[0].version}${installable[0].releaseDate ? ` · ${f.dateOnly(installable[0].releaseDate)}` : ''}` : 'Nenhuma versão que o Zeno instale sozinho foi encontrada.'}</div>
              </div>
            </label>
            <label className={`version${afterwards === 'installVersion' ? ' selected' : ''}`}>
              <input type="radio" name="after" checked={afterwards === 'installVersion'} disabled={installable.length < 2} onChange={() => setAfterwards('installVersion')} />
              <div className="grow">
                <b>Instalar uma versão específica</b>
                <div className="u-sub">Útil para voltar a uma versão que funcionava bem.</div>
                {afterwards === 'installVersion' ? (
                  <select value={versionId} onChange={(e) => setVersionId(e.target.value)} aria-label="Versão para instalar" style={{ marginTop: 6 }}>
                    {installable.map((v) => (
                      <option key={v.id} value={v.id}>
                        {v.version}
                        {v.releaseDate ? ` (${f.dateOnly(v.releaseDate)})` : ''}
                        {v.source === 'local' ? ' · já usada neste PC' : ''}
                      </option>
                    ))}
                  </select>
                ) : null}
              </div>
            </label>
            <label className={`version${afterwards === 'none' ? ' selected' : ''}`}>
              <input type="radio" name="after" checked={afterwards === 'none'} onChange={() => setAfterwards('none')} />
              <div className="grow">
                <b>Não instalar nada</b>
                <div className="u-sub">Você instala o driver por conta própria depois (ex. pelo site do fabricante).</div>
              </div>
            </label>
          </div>
          <label className="check">
            <input type="checkbox" checked={restorePoint} onChange={(e) => setRestorePoint(e.target.checked)} />
            Criar ponto de restauração antes (recomendado)
          </label>
        </div>
      ) : null}

      {step === 3 ? (
        <div className="stack" style={{ gap: 12 }}>
          <div className="callout danger">
            <Power size={18} />
            <div>
              <b>O PC vai reiniciar agora.</b> Feche os programas e salve seus arquivos: o que não estiver salvo será perdido.
            </div>
          </div>
          <ul className="confirm-body" style={{ margin: 0 }}>
            <li>
              Driver removido: <b>{VENDOR_LABEL[vendor] ?? vendor}</b> ({data.gpu.installedVersion || 'versão —'}).
            </li>
            <li>{afterText}</li>
            <li>{restorePoint ? 'Um ponto de restauração será criado antes.' : 'Sem ponto de restauração.'}</li>
            <li>O Windows vai reiniciar em Modo Seguro e voltar sozinho ao modo normal. Não desligue o PC no meio.</li>
          </ul>
          <label className="check">
            <input type="checkbox" checked={saved} onChange={(e) => setSaved(e.target.checked)} />
            Salvei meus arquivos e entendo que o PC vai reiniciar
          </label>
          {runError ? <ErrorBox message={runError} /> : null}
          {running ? <ProgressBox progress={progress} title="Preparando a limpeza" /> : null}
        </div>
      ) : null}

      <div className="modal-foot">
        {step === 0 ? (
          <Btn onClick={onClose}>Cancelar</Btn>
        ) : (
          <Btn onClick={() => setStep((s) => s - 1)} disabled={running || preparing}>
            Voltar
          </Btn>
        )}
        {step < 3 ? (
          <Btn variant="primary" disabled={!supported || (step === 1 && (!status?.downloaded || preparing)) || (step === 2 && afterwards === 'installVersion' && !versionId)} onClick={() => setStep((s) => s + 1)}>
            Continuar
          </Btn>
        ) : restoreFailed ? (
          <Btn variant="danger-solid" disabled={!saved || running} busy={running} onClick={() => void run(false)}>
            <Power size={14} /> Continuar sem ponto e reiniciar
          </Btn>
        ) : (
          <Btn variant="danger-solid" disabled={!saved || running} busy={running} onClick={() => void run(restorePoint)}>
            <Power size={14} /> Reiniciar e remover o driver
          </Btn>
        )}
      </div>
    </Modal>
  );
}

/** Limpeza com DDU agendada e ainda não executada: avisa e deixa cancelar (desfaz Modo Seguro e reinício). */
function PendingDdu({ onChanged }: { onChanged: () => void }) {
  const { client, toast } = useApp();
  const [busy, setBusy] = useState(false);
  const cancel = async (): Promise<void> => {
    setBusy(true);
    try {
      const r = await client.request('gpu.ddu.cancel');
      toast(r.message ?? (r.ok ? 'Limpeza cancelada.' : 'Não foi possível cancelar a limpeza.'), !r.ok);
      onChanged();
    } catch (e) {
      toast(errorMessage(e), true);
    } finally {
      setBusy(false);
    }
  };
  return (
    <div className="callout warn mt">
      <Power size={16} />
      <div className="grow">
        <b>Há uma limpeza do driver de vídeo agendada.</b>
        <div>No próximo reinício o PC entra no Modo Seguro, remove o driver e volta ao Windows normal. Se mudou de ideia, cancele antes de reiniciar.</div>
        <div className="row" style={{ marginTop: 8 }}>
          <Btn busy={busy} disabled={busy} onClick={() => void cancel()}>
            Cancelar limpeza agendada
          </Btn>
        </div>
      </div>
    </div>
  );
}

export function GpuCard() {
  const versions = useServiceData((c) => c.request('gpu.versions'), []);
  const dduStatus = useServiceData((c) => c.request('gpu.ddu.status'), []);
  const { systemGpu } = useSystemGpu();
  const [modal, setModal] = useState<'versions' | 'ddu' | null>(null);
  const d = versions.data;
  const name = d?.gpu.name ?? systemGpu?.name ?? 'Placa de vídeo';
  const installed = d?.gpu.installedVersion || systemGpu?.driverVersion || '—';
  const latest = d ? latestId(d.versions) : null;
  const latestV = d?.versions.find((v) => v.id === latest);
  const upToDate = d && latestV ? isInstalled(latestV, d.gpu.installedVersion) : null;

  return (
    <Card className="u-card gpu-card" style={{ marginBottom: 16 }}>
      <UHead icon={<PIcon icon={<MonitorCog />} look={LOOKS.gpu} />} title="Placa de vídeo" sub={name} />
      <div className="gpu-row">
        <div className="kv" style={{ flex: 1, gridTemplateColumns: 'repeat(3, minmax(0,1fr))' }}>
          <div>
            <div className="info-label">Versão instalada</div>
            <div className="info-value" title={installed}>
              {installed}
            </div>
          </div>
          <div>
            <div className="info-label">Mais recente conhecida</div>
            <div className="info-value">{versions.loading ? '…' : (latestV?.version ?? '—')}</div>
          </div>
          <div>
            <div className="info-label">Situação</div>
            <div className="info-value">
              {versions.loading ? '…' : upToDate == null ? '—' : upToDate ? <Badge level="good">Atualizada</Badge> : <Badge level="warning">Há versão mais nova</Badge>}
            </div>
          </div>
        </div>
        <div className="gpu-actions">
          <Pill icon={<RotateCw size={16} />} disabled={!d} busy={versions.loading} onClick={() => setModal('versions')}>
            Trocar versão
          </Pill>
          <Pill icon={<Trash2 size={16} />} disabled={!d} onClick={() => setModal('ddu')}>
            Remover driver (limpeza completa)
          </Pill>
        </div>
      </div>
      {versions.loading ? <Loading text="Buscando versões no DriverStore e no site do fabricante…" /> : null}
      {versions.error ? (
        <div className="mt">
          <ErrorBox message={versions.error} onRetry={versions.reload} />
        </div>
      ) : null}
      {d?.vendorError ? <p className="u-note">{d.vendorError}</p> : null}
      {dduStatus.data?.pending ? <PendingDdu onChanged={dduStatus.reload} /> : null}
      {modal === 'versions' && d ? (
        <VersionsModal
          data={d}
          onClose={(changed) => {
            setModal(null);
            if (changed) versions.reload();
          }}
        />
      ) : null}
      {modal === 'ddu' && d ? (
        <DduWizard
          data={d}
          onClose={() => {
            setModal(null);
            dduStatus.reload();
          }}
        />
      ) : null}
    </Card>
  );
}

/** Nome/versão pela `system.info` enquanto `gpu.versions` (mais lenta) não responde. */
function useSystemGpu() {
  const info = useServiceData((c) => c.request('system.info'), []);
  return { systemGpu: info.data?.gpus[0] ?? null };
}
