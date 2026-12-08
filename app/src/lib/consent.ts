// Espelho do contrato de consentimento do serviço (service/Zeno.Service/Protocol/Consent.cs).
// O mock aplica a mesma regra, para que o modo de demonstração falhe igual ao serviço real.

export const CONSENT_METHODS: ReadonlySet<string> = new Set([
  'drivers.install',
  'gpu.installVersion',
  'gpu.ddu.run',
  'system.restart',
  'health.memtest.schedule',
  'gamemode.apply',
  'net.dns.set',
  'actions.undo',
  'app.installMonitor'
]);

export const RECOVERY_METHODS: ReadonlySet<string> = new Set(['drivers.install', 'gpu.installVersion', 'gpu.ddu.run']);

/** Lança { code: 'consent_required' } como o serviço, se faltar o consentimento explícito. */
export function checkConsent(method: string, params: unknown): void {
  if (!CONSENT_METHODS.has(method)) return;
  const p = (params ?? {}) as Record<string, unknown>;
  if (p.confirmed !== true) throw Object.assign(new Error('Esta operação precisa de confirmação explícita.'), { code: 'consent_required' });
  if (RECOVERY_METHODS.has(method) && p.createRestorePoint === false && p.withoutRestorePoint !== true)
    throw Object.assign(new Error('Continuar sem ponto de restauração exige confirmação explícita.'), { code: 'consent_required' });
}
