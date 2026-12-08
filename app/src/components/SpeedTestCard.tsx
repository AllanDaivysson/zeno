// Teste de velocidade (download/upload) pela rede da Cloudflare.
import { ArrowDown, ArrowUp, Gauge, Timer } from 'lucide-react';
import { useState } from 'react';
import { errorMessage } from '../lib/client';
import * as f from '../lib/format';
import { useApp, useServiceData } from '../state';
import type { SpeedProgress, SpeedTestResult } from '../types';
import { Card, ErrorBox, LOOKS, PIcon, Pill, UHead } from './ui';

const mbps = (v: number | null | undefined): string => (v == null ? '—' : v >= 100 ? v.toFixed(0) : v.toFixed(1));

function Big({ icon, label, value, unit, live }: { icon: React.ReactNode; label: string; value: string; unit: string; live?: boolean }) {
  return (
    <div className="speed-big" data-live={live || undefined}>
      <div className="speed-label">
        {icon} {label}
      </div>
      <div className="speed-value">
        {value}
        <small>{unit}</small>
      </div>
    </div>
  );
}

export function SpeedTestCard() {
  const { client, running } = useApp();
  const history = useServiceData((c) => c.request('net.speedtest.history'), []);
  const [busy, setBusy] = useState(false);
  const [progress, setProgress] = useState<SpeedProgress | null>(null);
  const [live, setLive] = useState<{ down: number | null; up: number | null }>({ down: null, up: null });
  const [result, setResult] = useState<SpeedTestResult | null>(null);
  const [error, setError] = useState<string | null>(null);

  const last = result ?? history.data?.results[0] ?? null;
  const previous = (history.data?.results ?? []).slice(result ? 0 : 1, (result ? 0 : 1) + 5);

  const run = async (): Promise<void> => {
    setBusy(true);
    setError(null);
    setLive({ down: null, up: null });
    setProgress(null);
    const off = client.subscribe('net.speed', (p) => {
      setProgress(p);
      if (p.mbps != null) setLive((l) => (p.phase === 'download' ? { ...l, down: p.mbps } : p.phase === 'upload' ? { ...l, up: p.mbps } : l));
    });
    try {
      setResult(await client.request('net.speedtest'));
      history.reload();
    } catch (e) {
      setError(errorMessage(e));
    } finally {
      off();
      setBusy(false);
    }
  };

  const phase = busy ? progress?.phase : null;
  return (
    <Card>
      <div className="card-head">
        <UHead
          icon={<PIcon icon={<Gauge />} look={LOOKS.net} />}
          title="Velocidade da internet"
          sub={last && !busy ? `${last.server} · medido ${f.timeAgo(last.time)}` : 'Download, upload e latência pelo servidor da Cloudflare mais perto de você'}
        />
        <Pill primary icon={<Gauge size={16} />} busy={busy} disabled={!running || busy} onClick={() => void run()}>
          {busy ? 'Testando…' : last ? 'Testar de novo' : 'Testar velocidade'}
        </Pill>
      </div>
      {error ? <ErrorBox message={error} onRetry={() => void run()} /> : null}
      <div className="speed-grid">
        <Big icon={<ArrowDown size={15} />} label="Download" unit="Mbps" value={busy ? mbps(phase === 'download' ? live.down : live.down ?? null) : mbps(last?.downloadMbps)} live={phase === 'download'} />
        <Big icon={<ArrowUp size={15} />} label="Upload" unit="Mbps" value={busy ? mbps(phase === 'upload' ? live.up : null) : mbps(last?.uploadMbps)} live={phase === 'upload'} />
        <Big icon={<Timer size={15} />} label="Latência" unit="ms" value={busy ? '—' : last?.latencyMs != null ? last.latencyMs.toFixed(0) : '—'} />
        <Big icon={<Timer size={15} />} label="Jitter" unit="ms" value={busy ? '—' : last?.jitterMs != null ? last.jitterMs.toFixed(1) : '—'} />
      </div>
      {busy ? (
        <div className="speed-progress" role="status">
          <div className="speed-bar">
            <span style={{ width: `${progress?.percent ?? 2}%` }} />
          </div>
          <span className="help">{progress?.message ?? 'Conectando…'}</span>
        </div>
      ) : last ? (
        <p className="help">
          Usou {f.num(last.downloadedMb, 0)} MB de download e {f.num(last.uploadedMb, 0)} MB de upload. Para um resultado fiel, pause downloads e streaming durante o teste.
        </p>
      ) : (
        <p className="help">O teste dura uns 25 segundos e pode usar bastante dados (até ~1,5 GB em conexões muito rápidas).</p>
      )}
      {previous.length > 0 && !busy ? (
        <div className="table-wrap" style={{ marginTop: 8 }}>
          <table className="data">
            <thead>
              <tr>
                <th>Quando</th>
                <th>Download</th>
                <th>Upload</th>
                <th>Latência</th>
              </tr>
            </thead>
            <tbody>
              {previous.map((r) => (
                <tr key={r.time}>
                  <td>{f.dateTime(r.time)}</td>
                  <td>{mbps(r.downloadMbps)} Mbps</td>
                  <td>{mbps(r.uploadMbps)} Mbps</td>
                  <td>{r.latencyMs != null ? `${r.latencyMs.toFixed(0)} ms` : '—'}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      ) : null}
    </Card>
  );
}
