import { StrictMode } from 'react';
import { createRoot } from 'react-dom/client';
import { App } from './App';
import { ServiceClient } from './lib/client';
import { getHost } from './lib/host';
import { AppProvider, applyTheme } from './state';
import './styles.css';

applyTheme(null);

async function boot(): Promise<void> {
  const host = await getHost();
  const client = new ServiceClient(host);
  await client.connect();
  const root = document.getElementById('root');
  if (!root) throw new Error('Elemento #root não encontrado');
  createRoot(root).render(
    <StrictMode>
      <AppProvider host={host} client={client}>
        <App />
      </AppProvider>
    </StrictMode>
  );
}

boot().catch((e: unknown) => {
  const root = document.getElementById('root');
  if (root) {
    root.innerHTML = '';
    const box = document.createElement('div');
    box.className = 'error';
    box.style.margin = '40px';
    box.textContent = `Não foi possível iniciar a interface: ${e instanceof Error ? e.message : String(e)}`;
    root.append(box);
  }
});
