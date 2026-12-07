// Copia o instalador gerado pelo `tauri build` para zeno\release\Instalar Zeno.exe
import { copyFileSync, mkdirSync, readdirSync, statSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const appDir = join(dirname(fileURLToPath(import.meta.url)), '..');
const nsisDir = join(appDir, 'src-tauri', 'target', 'release', 'bundle', 'nsis');
const setups = readdirSync(nsisDir)
  .filter((f) => f.endsWith('-setup.exe'))
  .map((f) => join(nsisDir, f))
  .sort((a, b) => statSync(b).mtimeMs - statSync(a).mtimeMs);

if (!setups.length) {
  console.error(`Nenhum instalador encontrado em ${nsisDir}`);
  process.exit(1);
}

const releaseDir = join(appDir, '..', 'release');
mkdirSync(releaseDir, { recursive: true });
const target = join(releaseDir, 'Instalar Zeno.exe');
copyFileSync(setups[0], target);
console.log(`Instalador pronto: ${target}`);
