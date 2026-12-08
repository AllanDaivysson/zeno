// Aba "Otimizar": Modo Jogo, Saúde (discos e memória), Inicialização e Rede.
import { Activity, CheckCircle2, Gamepad2, Globe, HardDrive, MemoryStick, Power, RotateCw, Rocket, Wifi, XCircle } from 'lucide-react';
import { useEffect, useMemo, useState, type ReactNode } from 'react';
import { ProgressBox, useConfirm } from '../components/Modal';
import { AsyncView, Badge, Btn, Card, Empty, ErrorBox, LOOKS, MeterRow, PIcon, Pill, Segmented, Switch, UHead, ULine } from '../components/ui';
import { errorMessage } from '../lib/client';
import * as f from '../lib/format';
import { HEALTH_LABEL, diskLevel, errors, listOf, pingLevel, pingMethod, powerOn, sortPing, sortStartup, wear, wearLevel } from '../lib/v2';
import { useApp, useServiceData } from '../state';
import { AppIcon } from '../components/AppIcon';
import { SpeedTestCard } from '../components/SpeedTestCard';
import type { DiskHealth, DnsBenchmark, DnsProvider, GameModeItem, GameModeResult, NetProgress, PingResult, StartupItem } from '../types';

type Section = 'jogo' | 'saude' | 'inicio' | 'rede';

const SECTIONS: { value: Section; label: string }[] = [
  { value: 'jogo', label: 'Modo Jogo' },
  { value: 'saude', label: 'Saúde' },
  { value: 'inicio', label: 'Inicialização' },
  { value: 'rede', label: 'Rede' }
];

/** Lembra a seção aberta enquanto o app estiver aberto. */
let lastSection: Section = 'jogo';

// ---------------------------------------------------------------- Modo Jogo

const GM_TEXT: Record<string, { title: string; description: string }> = {
  ultimatePowerPlan: { title: 'Plano de energia Desempenho Máximo', description: 'Mantém CPU e barramentos sem economia de energia enquanto você joga.' },
  windowsGameMode: { title: 'Modo de Jogo do Windows', description: 'O Windows prioriza o jogo e evita atualizações e notificações durante a partida.' },
  hags: { title: 'Agendamento de GPU acelerado por hardware', description: 'A placa de vídeo organiza a própria memória; pode reduzir a latência. Precisa reiniciar.' },
  closeBackgroundApps: { title: 'Fechar apps pesados em segundo plano', description: 'Libera memória e CPU fechando os apps que você marcar.' },
  clearShaderCache: { title: 'Limpar o cache de shaders', description: 'Apaga o cache do DirectX e do driver; ajuda quando o jogo engasga depois de atualizar o driver. O primeiro carregamento fica mais lento.' },
  disableXboxGameBarCapture: { title: 'Desligar a gravação em segundo plano da Xbox Game Bar', description: 'A gravação contínua consome GPU e disco.' }
};

const gmText = (it: GameModeItem): { title: string; description: string } => ({
  title: it.title || GM_TEXT[it.id]?.title || it.id,
  description: it.description || GM_TEXT[it.id]?.description || ''
});

const IRREVERSIBLE = new Set(['closeBackgroundApps', 'clearShaderCache']);
const isIrreversible = (it: GameModeItem): boolean => it.undoable === false || IRREVERSIBLE.has(it.id);

function ResultList({ result }: { result: GameModeResult | null }) {
  if (!result?.results?.length) return null;
  return (
    <div className="mt">
      {result.results.map((r) => (
        <div className="result" key={r.id}>
          {r.ok ? <CheckCircle2 size={18} className="ok-ink" /> : <XCircle size={18} className="err-ink" />}
          <div>
            <b>{GM_TEXT[r.id]?.title ?? r.id}</b>
            <div className="sub">{r.message || (r.ok ? 'Aplicado.' : 'Falhou.')}</div>
          </div>
        </div>
      ))}
    </div>
  );
}

function GameMode() {
  const { client, toast } = useApp();
  const status = useServiceData((c) => c.request('gamemode.status'), []);
  const { ask, dialog } = useConfirm();
  const [chosen, setChosen] = useState<Set<string> | null>(null);
  const [apps, setApps] = useState<Set<string>>(new Set());
  const [result, setResult] = useState<GameModeResult | null>(null);

  const items = status.data?.items ?? [];
  // Seleção padrão: itens suportados que ainda não estão aplicados (fechar apps/limpar cache só se o usuário marcar).
  const selected = chosen ?? new Set(items.filter((i) => i.supported && !i.active && !isIrreversible(i)).map((i) => i.id));
  const toggle = (id: string): void => {
    const n = new Set(selected);
    if (n.has(id)) n.delete(id);
    else n.add(id);
    setChosen(n);
  };
  const toggleApp = (p: string): void =>
    setApps((s) => {
      const n = new Set(s);
      if (n.has(p)) n.delete(p);
      else n.add(p);
      return n;
    });

  const toApply = items.filter((i) => i.supported && selected.has(i.id) && (i.id !== 'closeBackgroundApps' || apps.size > 0));
  const closeList = (items.find((i) => i.id === 'closeBackgroundApps')?.apps ?? []).filter((a) => apps.has(a.process));

  const apply = (): void => {
    if (!toApply.length) return;
    const irreversible = toApply.filter(isIrreversible);
    const restart = toApply.some((i) => i.requiresRestart);
    ask({
      title: 'Ativar o Modo Jogo?',
      confirmLabel: 'Aplicar',
      body: (
        <>
          <p>Estas mudanças serão feitas agora:</p>
          <ul>
            {toApply.map((i) => (
              <li key={i.id}>
                <b>{gmText(i).title}</b>
                {i.id === 'closeBackgroundApps' ? `: fechar ${closeList.map((a) => a.name).join(', ')}` : ''}
                {i.requiresRestart ? ' (vale depois de reiniciar)' : ''}
              </li>
            ))}
          </ul>
          {restart ? <p className="help">Algumas mudanças só passam a valer depois de reiniciar o Windows; o Zeno não reinicia sozinho.</p> : null}
          {!irreversible.length ? null : <p className="help">O resto pode ser desfeito desligando o Modo Jogo.</p>}
        </>
      ),
      irreversible: irreversible.length
        ? `Sem desfazer: ${irreversible.map((i) => (i.id === 'closeBackgroundApps' ? 'os apps fechados não reabrem sozinhos (trabalho não salvo neles será perdido)' : i.id === 'clearShaderCache' ? 'o cache apagado não volta (é recriado aos poucos pelos jogos)' : gmText(i).title)).join('; ')}. As outras mudanças voltam ao desligar o Modo Jogo.`
        : undefined,
      footnote: 'Os valores anteriores ficam guardados: desligar o Modo Jogo restaura exatamente como estava.',
      onConfirm: async () => {
        const r = await client.request('gamemode.apply', { confirmed: true, items: toApply.map((i) => i.id), ...(closeList.length ? { closeApps: closeList.map((a) => a.process) } : {}) });
        setResult(r);
        setApps(new Set());
        setChosen(null);
        toast(r.rebootRequired ? 'Modo Jogo aplicado. Reinicie o PC para concluir.' : 'Modo Jogo aplicado.');
        status.reload();
      }
    });
  };

  const revert = (): void =>
    ask({
      title: 'Desligar o Modo Jogo?',
      confirmLabel: 'Restaurar como era',
      body: <p>O plano de energia, as opções do Windows e da Game Bar voltam exatamente aos valores de antes do Modo Jogo.</p>,
      irreversible: 'Apps fechados e o cache de shaders apagado não voltam: essas duas ações não têm desfazer.',
      onConfirm: async () => {
        const r = await client.request('gamemode.revert');
        setResult(r);
        toast(r.rebootRequired ? 'Modo Jogo desligado. Reinicie o PC para concluir.' : 'Modo Jogo desligado.');
        status.reload();
      }
    });

  return (
    <AsyncView state={status} loadingText="Lendo o estado atual do sistema…">
      {(s) => (
        <div className="stack">
          <Card className="ov">
            <div className="row between">
              <div className="row" style={{ gap: 12 }}>
                <PIcon icon={<Gamepad2 />} look={LOOKS.accent} />
                <div>
                  <h2 style={{ margin: 0 }}>Modo Jogo</h2>
                  <div className="sub">{s.active ? 'Ligado: as otimizações escolhidas estão aplicadas.' : 'Desligado. Marque o que aplicar e ligue.'}</div>
                </div>
              </div>
              <div className="row">
                {s.active ? <Badge level="good">Ligado</Badge> : <Badge level="neutral">Desligado</Badge>}
                <Switch label="Modo Jogo" checked={s.active} disabled={!s.active && !toApply.length} onChange={(v) => (v ? apply() : revert())} />
              </div>
            </div>
            <ResultList result={result} />
          </Card>

          <Card>
            {items.length === 0 ? (
              <Empty icon={<Gamepad2 />} title="Nenhuma otimização disponível">
                O serviço não informou itens do Modo Jogo para este PC.
              </Empty>
            ) : (
              <div className="gm-list">
                {items.map((it) => {
                  const t = gmText(it);
                  return (
                    <div className={`gm-item${!it.supported ? ' off' : ''}`} key={it.id}>
                      <label className="check gm-check">
                        <input type="checkbox" checked={it.supported && selected.has(it.id)} disabled={!it.supported || it.active} onChange={() => toggle(it.id)} aria-label={t.title} />
                      </label>
                      <div className="grow">
                        <div className="row" style={{ gap: 8 }}>
                          <b>{t.title}</b>
                          {it.active ? <Badge level="good">Aplicado</Badge> : null}
                          {it.requiresRestart ? <Badge level="warning">Precisa reiniciar</Badge> : null}
                          {isIrreversible(it) ? <Badge level="neutral">Sem desfazer</Badge> : null}
                          {!it.supported ? <Badge level="neutral">Não disponível</Badge> : null}
                        </div>
                        <div className="help">{!it.supported && it.unsupportedReason ? it.unsupportedReason : t.description}</div>
                        {it.state ? <div className="u-sub">{it.state}</div> : null}
                        {it.id === 'closeBackgroundApps' && it.supported ? (
                          it.apps?.length ? (
                            <div className="app-list" role="group" aria-label="Apps para fechar">
                              {it.apps.map((a) => (
                                <label key={a.process} className="check app-row">
                                  <input type="checkbox" checked={apps.has(a.process)} onChange={() => toggleApp(a.process)} />
                                  <span className="grow">
                                    {a.name} <span className="sub">({a.process})</span>
                                  </span>
                                  <span className="sub">{f.mb(a.memoryMb)}</span>
                                </label>
                              ))}
                              <div className="help">Marque só o que você não está usando. Processos do Windows nunca aparecem aqui.</div>
                            </div>
                          ) : (
                            <div className="u-sub">Nenhum app pesado conhecido aberto agora.</div>
                          )
                        ) : null}
                      </div>
                    </div>
                  );
                })}
              </div>
            )}
            <div className="row between mt">
              <span className="sub">{toApply.length ? `${toApply.length} item(ns) para aplicar` : 'Nada marcado para aplicar'}</span>
              <div className="row">
                {s.active ? (
                  <Btn onClick={revert}>
                    <RotateCw size={14} /> Desligar e restaurar
                  </Btn>
                ) : null}
                <Btn variant="primary" disabled={!toApply.length} onClick={apply}>
                  <Rocket size={14} /> Aplicar selecionados
                </Btn>
              </div>
            </div>
          </Card>
          {dialog}
        </div>
      )}
    </AsyncView>
  );
}

// ---------------------------------------------------------------- Saúde

function DiskCard({ d }: { d: DiskHealth }) {
  const lvl = diskLevel(d);
  return (
    <Card className="u-card">
      <UHead icon={<PIcon icon={<HardDrive />} look={LOOKS.disk} />} title={d.model || 'Disco'} sub={[d.type, d.sizeGb != null ? f.gb(d.sizeGb) : null].filter(Boolean).join(' · ') || undefined} />
      <div className="row" style={{ marginBottom: 12 }}>
        <Badge level={lvl === 'neutral' ? 'neutral' : lvl}>{HEALTH_LABEL[lvl]}</Badge>
        {d.healthStatus ? <span className="sub">Windows: {d.healthStatus === 'Healthy' ? 'Íntegro' : d.healthStatus === 'Warning' ? 'Aviso' : d.healthStatus === 'Unhealthy' ? 'Com falha' : d.healthStatus}</span> : null}
      </div>
      <MeterRow label="Desgaste (vida útil usada)" value={wear(d.wearPct)} pct={d.wearPct} level={wearLevel(d.wearPct)} />
      <p className="assessment">{d.assessment || '—'}</p>
      <div className="u-lines">
        <ULine label="Temperatura" value={f.temp(d.tempC)} muted={d.tempC == null} />
        <ULine label="Tempo ligado" value={powerOn(d.powerOnHours)} muted={d.powerOnHours == null} />
        <ULine label="Erros de mídia" value={errors(d.mediaErrors)} muted={d.mediaErrors == null} />
        <ULine label="Erros de leitura / escrita" value={`${errors(d.readErrors)} / ${errors(d.writeErrors)}`} muted={d.readErrors == null && d.writeErrors == null} />
        <ULine label="Desligamentos sem aviso" value={d.unsafeShutdowns == null ? '—' : f.num(d.unsafeShutdowns)} muted={d.unsafeShutdowns == null} />
        {d.availableSparePct != null ? <ULine label="Reserva disponível (NVMe)" value={f.pct(d.availableSparePct)} /> : null}
      </div>
      <div className="u-note">Fonte: {d.source || '—'}</div>
    </Card>
  );
}

function Memtest() {
  const { client, toast } = useApp();
  const res = useServiceData((c) => c.request('health.memtest.results'), []);
  const { ask, dialog } = useConfirm();
  const schedule = (restartNow: boolean): void =>
    ask({
      title: restartNow ? 'Agendar o teste e reiniciar agora?' : 'Agendar o teste de memória?',
      confirmLabel: restartNow ? 'Agendar e reiniciar' : 'Agendar',
      danger: restartNow,
      body: (
        <>
          <p>O Diagnóstico de Memória do Windows vai rodar uma vez no próximo reinício, antes do Windows abrir. Leva de 10 a 20 minutos; não desligue o PC enquanto ele roda.</p>
          {restartNow ? <p><b>O PC vai reiniciar em seguida.</b> Salve seus arquivos e feche os programas antes.</p> : <p>Nada acontece agora: o teste roda quando você reiniciar.</p>}
          <p className="help">O resultado aparece aqui depois que o Windows voltar.</p>
        </>
      ),
      footnote: null,
      onConfirm: async () => {
        const r = await client.request('health.memtest.schedule', { restartNow, confirmed: true });
        if (!r.ok) throw new Error(r.message || 'Não foi possível agendar o teste.');
        toast(r.message || (restartNow ? 'Teste agendado. Reiniciando…' : 'Teste agendado para o próximo reinício.'));
      }
    });
  return (
    <Card className="u-card">
      <UHead icon={<PIcon icon={<MemoryStick />} look={LOOKS.ram} />} title="Teste de memória (RAM)" sub="Diagnóstico de Memória do Windows" />
      <AsyncView state={res} loadingText="Lendo o último resultado…">
        {(r) => (
          <div className="stack" style={{ gap: 10 }}>
            <div className="row">
              {r.lastRun == null ? <Badge level="neutral">Nunca rodou</Badge> : r.passed === true ? <Badge level="good">Sem erros</Badge> : r.passed === false ? <Badge level="critical">Erros encontrados</Badge> : <Badge level="neutral">Sem resultado</Badge>}
              <span className="sub">Último teste: {f.dateTime(r.lastRun)}</span>
            </div>
            <p className="assessment" style={{ margin: 0 }}>
              {r.message || '—'}
            </p>
          </div>
        )}
      </AsyncView>
      <div className="row mt">
        <Btn onClick={() => schedule(false)}>Agendar para o próximo reinício</Btn>
        <Btn variant="danger" onClick={() => schedule(true)}>
          <Power size={14} /> Agendar e reiniciar agora
        </Btn>
      </div>
      {dialog}
    </Card>
  );
}

function Health() {
  const disks = useServiceData((c) => c.request('health.disks').then((r) => listOf<DiskHealth>(r, 'disks')), []);
  return (
    <div className="stack">
      <div className="row between">
        <h2 style={{ margin: 0 }}>Discos</h2>
        <Btn small onClick={disks.reload} busy={disks.loading}>
          <RotateCw size={13} /> Ler de novo
        </Btn>
      </div>
      <AsyncView state={disks} loadingText="Lendo os contadores de confiabilidade dos discos…">
        {(list) =>
          list.length === 0 ? (
            <Card>
              <Empty icon={<HardDrive />} title="Nenhum disco informado">
                O Windows não forneceu dados de saúde para os discos deste PC.
              </Empty>
            </Card>
          ) : (
            <div className="grid two">
              {list.map((d, i) => (
                <DiskCard key={`${i}:${d.model}`} d={d} />
              ))}
            </div>
          )
        }
      </AsyncView>
      <h2 style={{ margin: '6px 0 0' }}>Memória</h2>
      <Memtest />
    </div>
  );
}

// ---------------------------------------------------------------- Inicialização

function Startup() {
  const { client, toast } = useApp();
  const list = useServiceData((c) => c.request('startup.list').then((r) => listOf<StartupItem>(r, 'items')), []);
  const { ask, dialog } = useConfirm();
  const items = useMemo(() => (list.data ? sortStartup(list.data) : undefined), [list.data]);

  const setEnabled = (it: StartupItem, enabled: boolean): void => {
    const self = /zeno/i.test(it.name) || /zeno/i.test(it.command);
    ask({
      title: enabled ? `Ativar “${it.name}” na inicialização?` : `Desativar “${it.name}” na inicialização?`,
      confirmLabel: enabled ? 'Ativar' : 'Desativar',
      body: (
        <>
          <p>{enabled ? 'O programa volta a abrir sozinho quando você entrar no Windows.' : 'O programa deixa de abrir sozinho quando você entrar no Windows. Ele continua instalado e você pode abri-lo normalmente.'}</p>
          <p className="help">
            Mesmo mecanismo do Gerenciador de Tarefas ({it.location}); a entrada não é apagada.
          </p>
          {self && !enabled ? (
            <p>
              <b>Este é o próprio Zeno.</b> Sem ele na inicialização, o monitoramento de crashes e temperaturas só funciona quando você abrir o app.
            </p>
          ) : null}
        </>
      ),
      footnote: 'Dá para voltar atrás aqui mesmo, a qualquer momento.',
      onConfirm: async () => {
        await client.request('startup.setEnabled', { id: it.id, enabled });
        list.setData((prev) => prev?.map((x) => (x.id === it.id ? { ...x, enabled } : x)));
        toast(enabled ? `${it.name} ativado na inicialização.` : `${it.name} desativado na inicialização.`);
      }
    });
  };

  return (
    <Card>
      <div className="card-head">
        <div>
          <h2>Programas que abrem com o Windows</h2>
          <div className="sub">Desativar não desinstala nada; só impede que o programa abra sozinho.</div>
        </div>
        <Btn small onClick={list.reload} busy={list.loading}>
          <RotateCw size={13} /> Atualizar
        </Btn>
      </div>
      <AsyncView state={{ ...list, data: items }} loadingText="Lendo o registro, as pastas de inicialização e as tarefas agendadas…">
        {(rows) =>
          rows.length === 0 ? (
            <Empty icon={<Rocket />} title="Nenhum programa na inicialização" />
          ) : (
            <div className="table-wrap">
              <table className="data startup">
                <thead>
                  <tr>
                    <th>Programa</th>
                    <th>Editor</th>
                    <th>Local</th>
                    <th>Impacto</th>
                    <th>Ativado</th>
                  </tr>
                </thead>
                <tbody>
                  {rows.map((it) => (
                    <tr key={it.id} className={it.enabled ? undefined : 'muted-row'}>
                      <td>
                        <div className="app-cell">
                          <AppIcon src={it.icon} name={it.name} size={28} />
                          <div style={{ minWidth: 0 }}>
                            <div className="cell-title" title={it.command}>
                              {it.name}
                            </div>
                            <div className="cell-sub" title={it.command}>
                              {it.command}
                            </div>
                          </div>
                        </div>
                      </td>
                      <td>
                        <div className="cell-title">{it.publisher || '—'}</div>
                        <div className="cell-sub">{it.signed == null ? 'assinatura —' : it.signed ? 'assinado digitalmente' : 'sem assinatura'}</div>
                      </td>
                      <td className="nowrap">{it.location}</td>
                      <td title={it.impactSource ?? 'Sem medição real do impacto neste PC'}>
                        {it.impact ? <Badge level={it.impact === 'alto' ? 'critical' : it.impact === 'médio' ? 'warning' : 'good'}>{it.impact}</Badge> : '—'}
                      </td>
                      <td>
                        <Switch label={`${it.name} na inicialização`} checked={it.enabled} onChange={(v) => setEnabled(it, v)} />
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )
        }
      </AsyncView>
      <p className="note">Impacto só aparece quando dá para medir de verdade (atrasos registrados pelo Windows no boot); sem medição, fica “—”.</p>
      {dialog}
    </Card>
  );
}

// ---------------------------------------------------------------- Rede

const DNS_NAME: Record<string, string> = { cloudflare: 'Cloudflare', google: 'Google', quad9: 'Quad9', dhcp: 'Automático (do roteador/provedor)', custom: 'Personalizado' };

function Ping() {
  const { client, running } = useApp();
  const [busy, setBusy] = useState(false);
  const [progress, setProgress] = useState<NetProgress | null>(null);
  const [rows, setRows] = useState<PingResult[] | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [at, setAt] = useState<string | null>(null);

  const run = async (): Promise<void> => {
    setBusy(true);
    setError(null);
    setProgress(null);
    const off = client.subscribe('net.progress', setProgress);
    try {
      setRows(sortPing(listOf<PingResult>(await client.request('net.ping', {}), 'results')));
      setAt(new Date().toISOString());
    } catch (e) {
      setError(errorMessage(e));
    } finally {
      off();
      setBusy(false);
    }
  };

  return (
    <Card>
      <div className="card-head">
        <UHead icon={<PIcon icon={<Activity />} look={LOOKS.net} />} title="Ping para jogos" sub={at ? `Medido ${f.timeAgo(at)}` : '20 amostras por destino: latência, variação (jitter) e perda'} />
        <Pill primary icon={<Activity size={16} />} busy={busy} disabled={!running || busy} onClick={() => void run()}>
          {busy ? 'Medindo…' : rows ? 'Medir de novo' : 'Testar ping'}
        </Pill>
      </div>
      {busy ? <ProgressBox progress={progress} title="Medindo" fallback="Enviando pacotes…" /> : null}
      {error ? <ErrorBox message={error} onRetry={() => void run()} /> : null}
      {rows ? (
        rows.length === 0 ? (
          <Empty icon={<Wifi />} title="Nenhum destino medido" />
        ) : (
          <div className="table-wrap">
            <table className="data">
              <thead>
                <tr>
                  <th>Destino</th>
                  <th>Método</th>
                  <th>Latência</th>
                  <th>Jitter</th>
                  <th>Perda</th>
                  <th>Qualidade</th>
                </tr>
              </thead>
              <tbody>
                {rows.map((r) => {
                  const lvl = pingLevel(r);
                  return (
                    <tr key={r.target}>
                      <td>
                        <div className="cell-title">{r.name}</div>
                        <div className="cell-sub">{r.error ? r.error : r.target}</div>
                      </td>
                      <td className="nowrap">{pingMethod(r.method)}</td>
                      <td>{f.num(r.avgMs, 0, 'ms')}</td>
                      <td>{f.num(r.jitterMs, 1, 'ms')}</td>
                      <td>{f.pct(r.lossPct)}</td>
                      <td>
                        <Badge level={lvl === 'neutral' ? 'neutral' : lvl}>{lvl === 'good' ? 'Boa' : lvl === 'warning' ? 'Regular' : 'Ruim'}</Badge>
                      </td>
                    </tr>
                  );
                })}
              </tbody>
            </table>
          </div>
        )
      ) : !busy && !error ? (
        <p className="help">Nada é alterado: o teste só envia pacotes de ping (ou abre conexões TCP na porta 443 quando o ping é bloqueado).</p>
      ) : null}
    </Card>
  );
}

function Dns() {
  const { client, running, toast } = useApp();
  const [busy, setBusy] = useState(false);
  const [progress, setProgress] = useState<NetProgress | null>(null);
  const [data, setData] = useState<DnsBenchmark | null>(null);
  const [error, setError] = useState<string | null>(null);
  const { ask, dialog } = useConfirm();

  const bench = async (): Promise<void> => {
    setBusy(true);
    setError(null);
    setProgress(null);
    const off = client.subscribe('net.progress', setProgress);
    try {
      setData(await client.request('net.dns.benchmark'));
    } catch (e) {
      setError(errorMessage(e));
    } finally {
      off();
      setBusy(false);
    }
  };

  const fastest = useMemo(() => {
    const ok = (data?.results ?? []).filter((r) => r.avgMs != null);
    return ok.sort((a, b) => (a.avgMs ?? 0) - (b.avgMs ?? 0))[0]?.provider ?? null;
  }, [data]);

  const setProvider = (provider: DnsProvider | 'auto'): void => {
    const name = provider === 'auto' ? 'automático' : DNS_NAME[provider];
    ask({
      title: provider === 'auto' ? 'Voltar o DNS para o automático?' : `Usar o DNS da ${name}?`,
      confirmLabel: provider === 'auto' ? 'Voltar ao automático' : `Usar ${name}`,
      body: (
        <>
          <p>
            {provider === 'auto'
              ? 'O adaptador de rede ativo volta a usar o DNS que vinha antes (o automático do roteador/provedor ou o valor salvo).'
              : `O adaptador de rede ativo${data?.current?.adapter ? ` (${data.current.adapter})` : ''} passa a usar os servidores DNS da ${name}, em IPv4 e IPv6.`}
          </p>
          <p className="help">O cache de DNS do Windows é limpo em seguida. A internet pode piscar por um ou dois segundos.</p>
        </>
      ),
      footnote: 'A configuração anterior fica guardada: use “Voltar ao automático” ou o Histórico de ações para desfazer.',
      onConfirm: async () => {
        const r = await client.request('net.dns.set', { provider, confirmed: true });
        if (!r.ok) throw new Error(r.message || 'Não foi possível trocar o DNS.');
        toast(r.message || 'DNS alterado.');
        await bench().catch(() => undefined);
      }
    });
  };

  const cur = data?.current;
  return (
    <Card>
      <div className="card-head">
        <UHead icon={<PIcon icon={<Globe />} look={LOOKS.accent} />} title="DNS" sub="Tempo para encontrar endereços de sites e servidores de jogos" />
        <Pill icon={<Activity size={16} />} busy={busy} disabled={!running || busy} onClick={() => void bench()}>
          {busy ? 'Comparando…' : data ? 'Comparar de novo' : 'Comparar DNS'}
        </Pill>
      </div>
      {busy ? <ProgressBox progress={progress} title="Comparando servidores" fallback="Consultando 10 domínios em cada servidor…" /> : null}
      {error ? <ErrorBox message={error} onRetry={() => void bench()} /> : null}
      {data ? (
        <>
          <div className="kv" style={{ marginBottom: 12 }}>
            <div>
              <div className="info-label">Provedor atual</div>
              <div className="info-value">{cur?.provider ? (DNS_NAME[cur.provider] ?? cur.provider) : '—'}</div>
            </div>
            <div>
              <div className="info-label">Servidores</div>
              <div className="info-value" title={cur?.servers.join(', ')}>
                {cur?.servers.length ? cur.servers.join(', ') : '—'}
              </div>
            </div>
            <div>
              <div className="info-label">Adaptador</div>
              <div className="info-value" title={cur?.adapter ?? undefined}>
                {cur?.adapter ?? '—'}
              </div>
            </div>
          </div>
          <div className="table-wrap">
            <table className="data">
              <thead>
                <tr>
                  <th>Servidor</th>
                  <th>Tempo médio</th>
                  <th>Falhas</th>
                  <th />
                </tr>
              </thead>
              <tbody>
                {data.results.map((r) => (
                  <tr key={r.provider}>
                    <td>
                      <div className="cell-title">
                        {r.name} {r.provider === fastest ? <Badge level="good">Mais rápido</Badge> : null}
                      </div>
                      <div className="cell-sub">{r.servers.join(', ') || '—'}</div>
                    </td>
                    <td>{f.num(r.avgMs, 0, 'ms')}</td>
                    <td>{r.failures == null ? '—' : f.num(r.failures)}</td>
                    <td>
                      {r.provider === 'current' || r.provider === cur?.provider ? (
                        <span className="sub">Em uso</span>
                      ) : (
                        <Btn small onClick={() => setProvider(r.provider as DnsProvider)}>
                          Usar
                        </Btn>
                      )}
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
          <div className="row mt">
            <Btn disabled={cur?.provider === 'dhcp'} onClick={() => setProvider('auto')}>
              <RotateCw size={14} /> Voltar ao automático
            </Btn>
          </div>
        </>
      ) : !busy && !error ? (
        <p className="help">Compara o DNS atual com Cloudflare, Google e Quad9. Nada é alterado sem você clicar em “Usar”.</p>
      ) : null}
      {dialog}
    </Card>
  );
}

function Network() {
  return (
    <div className="stack">
      <SpeedTestCard />
      <Ping />
      <Dns />
    </div>
  );
}

// ---------------------------------------------------------------- página

const SUB: Record<Section, string> = {
  jogo: 'Otimizações reversíveis com um clique para jogar.',
  saude: 'Desgaste e erros dos discos e teste da memória RAM.',
  inicio: 'Programas que abrem sozinhos ao entrar no Windows.',
  rede: 'Velocidade da internet, latência para servidores de jogos e DNS.'
};

export function Optimize() {
  const [section, setSectionState] = useState<Section>(lastSection);
  // Seções já abertas continuam montadas (escondidas) para manter resultados de testes.
  const [mounted, setMounted] = useState<Set<Section>>(() => new Set([lastSection]));
  const setSection = (s: Section): void => {
    lastSection = s;
    setSectionState(s);
    setMounted((m) => (m.has(s) ? m : new Set([...m, s])));
  };
  useEffect(() => {
    lastSection = section;
  }, [section]);

  const views: Record<Section, ReactNode> = { jogo: <GameMode />, saude: <Health />, inicio: <Startup />, rede: <Network /> };

  return (
    <>
      <div className="page-head">
        <div>
          <h1>Otimizar</h1>
          <div className="sub">{SUB[section]}</div>
        </div>
        <div className="actions">
          <Segmented<Section> label="Seção" value={section} onChange={setSection} options={SECTIONS} />
        </div>
      </div>
      {SECTIONS.map((s) =>
        mounted.has(s.value) ? (
          <div key={s.value} hidden={s.value !== section}>
            {views[s.value]}
          </div>
        ) : null
      )}
      {section === 'jogo' ? <p className="note">Tudo aqui pede confirmação antes de mudar algo no PC; o que é reversível fica no Histórico de ações (em Ajustes).</p> : null}
    </>
  );
}
