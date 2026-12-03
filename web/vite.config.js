import { defineConfig } from 'vite'
import vue from '@vitejs/plugin-vue'

// Aspire 注入 API 地址与 Vite 端口；直接启动仍使用原本的本地开发地址。
const apiBaseUrl = process.env.API_BASE_URL || 'http://localhost:5219'

export default defineConfig({
  plugins: [vue()],
  server: {
    port: Number(process.env.PORT) || 5173,
    strictPort: true,
    proxy: {
      '/api': { target: apiBaseUrl, changeOrigin: true },
      '/hubs': {
        target: apiBaseUrl,
        changeOrigin: true,
        ws: true // SignalR WebSocket
      },
      '/v1': { target: apiBaseUrl, changeOrigin: true },
      '/health': { target: apiBaseUrl, changeOrigin: true }
    }
  }
})
