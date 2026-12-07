import { describe, expect, it } from 'vitest';
import * as f from '../lib/format';

describe('format', () => {
  it('mostra traço para valores ausentes', () => {
    for (const fn of [f.pct, f.temp, f.clock, f.mb, f.kbps, f.watts, f.rpm, f.duration, f.fps, f.ms]) {
      expect(fn(null)).toBe('—');
      expect(fn(undefined)).toBe('—');
      expect(fn(Number.NaN)).toBe('—');
    }
    expect(f.dateTime(null)).toBe('—');
    expect(f.dateTime('não é data')).toBe('—');
    expect(f.timeAgo(undefined)).toBe('—');
  });

  it('ventoinha parada (zero-RPM) não vira traço', () => {
    expect(f.rpm(0)).toBe('0 RPM (parado)');
    expect(f.rpm(1450.4)).toBe('1.450 RPM');
  });

  it('formata números em pt-BR', () => {
    expect(f.pct(37.4)).toBe('37%');
    expect(f.pct(37.46, 1)).toBe('37,5%');
    expect(f.temp(71.6)).toBe('72 °C');
    expect(f.num(1234.5, 1, 'MHz')).toBe('1.234,5 MHz');
    expect(f.watts(4.25)).toBe('4,3 W');
    expect(f.watts(65.2)).toBe('65 W');
    expect(f.ms(6.94)).toBe('6,9 ms');
  });

  it('formata clocks, memória e rede', () => {
    expect(f.clock(4100)).toBe('4,10 GHz');
    expect(f.clock(800)).toBe('800 MHz');
    expect(f.mb(512)).toBe('512 MB');
    expect(f.mb(8192)).toBe('8,0 GB');
    expect(f.mb(16384 * 10)).toBe('160 GB');
    expect(f.gb(500)).toBe('500 GB');
    expect(f.gb(2000)).toBe('2,0 TB');
    expect(f.kbps(850)).toBe('850 kb/s');
    expect(f.kbps(12_400)).toBe('12,4 Mb/s');
    expect(f.kbps(250_000)).toBe('250 Mb/s');
  });

  it('formata durações', () => {
    expect(f.duration(45)).toBe('45 s');
    expect(f.duration(12 * 60 + 5)).toBe('12 min');
    expect(f.duration(3600 + 5 * 60)).toBe('1 h 05 min');
    expect(f.duration(3 * 86400 + 4 * 3600)).toBe('3 d 4 h');
    expect(f.duration(-1)).toBe('—');
  });

  it('tempo relativo', () => {
    const now = Date.parse('2026-12-07T12:00:00Z');
    expect(f.timeAgo('2026-12-07T11:59:30Z', now)).toBe('agora');
    expect(f.timeAgo('2026-12-07T11:45:00Z', now)).toBe('há 15 min');
    expect(f.timeAgo('2026-12-07T09:00:00Z', now)).toBe('há 3 h');
    expect(f.timeAgo('2026-12-04T12:00:00Z', now)).toBe('há 3 d');
  });

  it('níveis de carga e temperatura', () => {
    expect(f.loadLevel(null)).toBe('good');
    expect(f.loadLevel(74)).toBe('good');
    expect(f.loadLevel(75)).toBe('warning');
    expect(f.loadLevel(90)).toBe('critical');
    expect(f.tempLevel(79, 90)).toBe('good');
    expect(f.tempLevel(80, 90)).toBe('warning');
    expect(f.tempLevel(90, 90)).toBe('critical');
  });

  it('converte teclas em atalho do global-shortcut', () => {
    const ev = (code: string, mods: Partial<{ ctrlKey: boolean; altKey: boolean; shiftKey: boolean; metaKey: boolean }> = {}, key = '') => ({
      key,
      code,
      ctrlKey: false,
      altKey: false,
      shiftKey: false,
      metaKey: false,
      ...mods
    });
    expect(f.hotkeyFromEvent(ev('F10', { shiftKey: true }))).toBe('Shift+F10');
    expect(f.hotkeyFromEvent(ev('KeyO', { ctrlKey: true, altKey: true }))).toBe('Ctrl+Alt+O');
    expect(f.hotkeyFromEvent(ev('Digit5', { ctrlKey: true }))).toBe('Ctrl+5');
    expect(f.hotkeyFromEvent(ev('F9'))).toBe('F9');
    expect(f.hotkeyFromEvent(ev('KeyW'))).toBeNull();
    expect(f.hotkeyFromEvent(ev('ShiftLeft', { shiftKey: true }, 'Shift'))).toBeNull();
  });
});

describe('dateOnly', () => {
  it('mostra datas de calendário em UTC', () => {
    expect(f.dateOnly('2025-09-18T00:00:00Z')).toBe('18/09/2025');
  });
});
