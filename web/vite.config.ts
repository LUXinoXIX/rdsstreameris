import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react';

// Build ide priamo do wwwroot portálu; v režime dev sa API proxuje na bežiaci portál.
export default defineConfig({
  plugins: [react()],
  build: {
    outDir: '../src/Rsx.Portal/wwwroot',
    emptyOutDir: true,
    chunkSizeWarningLimit: 1500,
  },
  server: {
    proxy: {
      '/api': { target: 'http://localhost:5080', ws: true },
      '/branding': 'http://localhost:5080',
      '/manifest.webmanifest': 'http://localhost:5080',
    },
  },
});
