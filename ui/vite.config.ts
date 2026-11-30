import react from '@vitejs/plugin-react'
import { defineConfig } from 'vite'

// Built output is copied into the desktop app's wwwroot by Mira.Desktop.csproj.
// For live development: `npm run dev`, then launch MIRA (Debug) with MIRA_UI_DEV_URL=http://localhost:5173.
export default defineConfig({
  plugins: [react()],
  base: './',
  server: { port: 5173, strictPort: true },
  build: { outDir: 'dist', emptyOutDir: true, sourcemap: false },
})
