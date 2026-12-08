import { describe, expect, it } from 'vitest';
import { pendingSteps, riskInfo } from '../lib/fix';
import type { FixRun, FixStep } from '../types';

describe('riskInfo', () => {
  it('rotula os quatro níveis do serviço', () => {
    expect(riskInfo('info').label).toBe('Leitura');
    expect(riskInfo('safe').label).toBe('Segura');
    expect(riskInfo('moderate').label).toBe('Moderada');
    expect(riskInfo('critical').label).toBe('Crítica');
  });

  it('crítico usa o nível de alerta mais alto e avisa sobre reinício/drivers/rede', () => {
    const c = riskInfo('critical');
    expect(c.level).toBe('critical');
    expect(c.approval).toMatch(/drivers/);
    expect(c.approval).toMatch(/reiniciar/);
  });

  it('nível desconhecido ou ausente é tratado como crítico (nunca como seguro)', () => {
    expect(riskInfo(undefined).level).toBe('critical');
    expect(riskInfo('qualquer' as never).level).toBe('critical');
  });

  it('mantém compatibilidade com execuções antigas ("risky")', () => {
    expect(riskInfo('risky').label).toBe('Arriscada');
    expect(riskInfo('risky').level).toBe('warning');
  });
});

describe('pendingSteps', () => {
  const step = (s: Partial<FixStep>): FixStep => ({ actionId: 'a', time: '2026-12-08T00:00:00Z', kind: 'action', title: 't', state: 'ok', ...s });
  it('inclui ação crítica parada por falta de ponto de restauração', () => {
    const run = {
      runId: 'r',
      crashId: 'c',
      status: 'waiting_approval',
      startedAt: '2026-12-08T00:00:00Z',
      endedAt: null,
      summary: null,
      steps: [step({ actionId: 'x', risk: 'critical', state: 'pending_approval', recoveryWarning: 'Sem ponto.' }), step({ actionId: 'y' })],
    } as FixRun;
    expect(pendingSteps(run).map((s) => s.actionId)).toEqual(['x']);
  });
});

describe('checkConsent (espelho do contrato do serviço)', () => {
  it('bloqueia operações sensíveis sem confirmed: true', async () => {
    const { checkConsent, CONSENT_METHODS } = await import('../lib/consent');
    for (const m of CONSENT_METHODS) {
      expect(() => checkConsent(m, {})).toThrow();
      expect(() => checkConsent(m, { confirmed: 'true' })).toThrow();
      expect(() => checkConsent(m, { confirmed: true })).not.toThrow();
    }
  });

  it('sem ponto de restauração só com withoutRestorePoint: true', async () => {
    const { checkConsent } = await import('../lib/consent');
    expect(() => checkConsent('gpu.ddu.run', { confirmed: true, createRestorePoint: false })).toThrow(/ponto de restauração/);
    expect(() => checkConsent('gpu.ddu.run', { confirmed: true, createRestorePoint: false, withoutRestorePoint: true })).not.toThrow();
  });

  it('leitura não exige consentimento', async () => {
    const { checkConsent } = await import('../lib/consent');
    expect(() => checkConsent('drivers.scan', undefined)).not.toThrow();
  });
});

describe('contrato do serviço espelhado na interface', () => {
  it('lista de consentimento do TS é igual à do serviço', async () => {
    const { readFileSync } = await import('node:fs');
    const { CONSENT_METHODS } = await import('../lib/consent');
    const cs = readFileSync(new URL('../../../service/Zeno.Service/Protocol/Consent.cs', import.meta.url), 'utf8');
    const block = cs.slice(cs.indexOf('Methods ='), cs.indexOf('RecoveryMethods'));
    const service = [...block.matchAll(/\["([a-zA-Z.]+)"\]/g)].map((m) => m[1]).sort();
    expect([...CONSENT_METHODS].sort()).toEqual(service);
  });

  it('recusar uma ação da correção não passa pelo auxiliar de administrador', async () => {
    const { readFileSync } = await import('node:fs');
    const panel = readFileSync(new URL('../components/FixPanel.tsx', import.meta.url), 'utf8');
    expect(panel).toContain("client.request('fix.reject'");
    expect(panel).not.toMatch(/approved,\n/);
  });
});
