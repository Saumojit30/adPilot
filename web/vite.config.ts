import { defineConfig } from 'vitest/config'
import vue from '@vitejs/plugin-vue'

// Same-origin everywhere (T8 design §7): dev proxies /api to the Api
// host port; production nginx reverse-proxies. No CORS surface.
export default defineConfig({
  plugins: [vue()],
  server: {
    port: 5173,
    proxy: { '/api': 'http://localhost:5000' },
  },
  test: {
    environment: 'jsdom',
    globals: true,
    include: ['src/__tests__/**/*.spec.ts'],
    setupFiles: ['src/__tests__/setup.ts'],
  },
})
