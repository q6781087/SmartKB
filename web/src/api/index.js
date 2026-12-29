import axios from 'axios'
import { useAuthStore } from '../stores/auth'
import router from '../router'
import { buildDocumentUploadForm } from './documentUpload.js'

const http = axios.create({ baseURL: '/api', timeout: 30000 })

// 请求拦截：附 JWT
http.interceptors.request.use((config) => {
  const auth = useAuthStore()
  if (auth.token) config.headers.Authorization = `Bearer ${auth.token}`
  return config
})

// 响应拦截：401 一律回登录页；业务错误统一 ElMessage
http.interceptors.response.use(
  (resp) => resp.data,
  (err) => {
    const auth = useAuthStore()
    if (err.response?.status === 401) {
      auth.logout()
      router.push('/login')
    }
    const data = err.response?.data
    // 业务异常 / 网关错误：{ message }；模型校验 400：ValidationProblemDetails { title, errors }
    let msg = data?.message
    if (!msg && data?.errors) {
      const first = Object.values(data.errors).flat()[0]
      msg = first || data.title
    }
    return Promise.reject(new Error(msg || err.message || '请求失败'))
  }
)

// ---------- API 聚合 ----------

export const api = {
  // 认证
  login: (data) => http.post('/auth/login', data),
  changePassword: (data) => http.post('/auth/change-password', data),

  // 用户
  users: {
    list: () => http.get('/users'),
    create: (d) => http.post('/users', d),
    update: (id, d) => http.put(`/users/${id}`, d),
    resetPassword: (id, d) => http.put(`/users/${id}/password`, d),
    remove: (id) => http.delete(`/users/${id}`)
  },

  // 角色
  roles: {
    list: () => http.get('/roles'),
    create: (d) => http.post('/roles', d),
    remove: (id) => http.delete(`/roles/${id}`)
  },

  // 知识库
  kbs: {
    list: () => http.get('/kbs'),
    create: (d) => http.post('/kbs', d),
    update: (id, d) => http.put(`/kbs/${id}`, d),
    remove: (id) => http.delete(`/kbs/${id}`),
    permissions: (kbId) => http.get(`/kbs/${kbId}/permissions`),
    grant: (d) => http.post('/kbs/permissions', d),
    revoke: (permissionId) => http.delete(`/kbs/permissions/${permissionId}`)
  },

  // 文档（路由均带 kbId：/kbs/{kbId}/documents）
  docs: {
    list: (kbId) => http.get(`/kbs/${kbId}/documents`),
    upload: (kbId, file, metadataJson, replace) => {
      const form = buildDocumentUploadForm(file, metadataJson)
      if (replace) form.append('replace', 'true')
      return http.post(`/kbs/${kbId}/documents`, form, {
        headers: { 'Content-Type': 'multipart/form-data' },
        timeout: 120000
      })
    },
    retry: (kbId, id) => http.post(`/kbs/${kbId}/documents/${id}/retry`),
    setEnabled: (kbId, id, enabled) => http.put(`/kbs/${kbId}/documents/${id}/enabled`, { enabled }),
    remove: (kbId, id) => http.delete(`/kbs/${kbId}/documents/${id}`),
    grants: (kbId, id) => http.get(`/kbs/${kbId}/documents/${id}/grants`),
    setGrants: (kbId, id, d) => http.put(`/kbs/${kbId}/documents/${id}/grants`, d)
  },

  // 会话
  chats: {
    list: () => http.get('/chats'),
    messages: (id) => http.get(`/chats/${id}/messages`),
    remove: (id) => http.delete(`/chats/${id}`)
  },

  // AI 观测（管理员）
  usage: {
    summary: (days = 30) => http.get('/ai-usage/summary', { params: { days } }),
    daily: (days = 30) => http.get('/ai-usage/daily', { params: { days } }),
    recent: (limit = 50) => http.get('/ai-usage/recent', { params: { limit } })
  },

  // 调用级成本账本（管理员）
  cost: {
    summary: (days = 30) => http.get('/cost/summary', { params: { days } })
  },

  // RAG / Agent 运行时配置（仅管理员）
  settings: {
    testModel: (data) => http.post('/settings/models/test', data),
    rebuildEmbedding: () => http.post('/settings/models/rebuild'),
    cancelEmbedding: () => http.post('/settings/models/cancel'),
    list: () => http.get('/settings'),
    update: (d) => http.put('/settings', d),
    reset: () => http.post('/settings/reset')
  },

  // 操作审计日志（仅管理员）
  audit: {
    list: (params) => http.get('/audit-logs', { params }),
    approvals: (params) => http.get('/audit-logs/approvals', { params })
  },

  // 评测
  eval: {
    cases: (params) => http.get('/eval/cases', { params }),
    upsertCase: (data) => http.post('/eval/cases', data),
    deleteCase: (id) => http.delete(`/eval/cases/${id}`),
    run: (data) => http.post('/eval/runs', data),
    runs: (params) => http.get('/eval/runs', { params }),
    runAnswer: (data) => http.post('/eval/answer-runs', data),
    answerRuns: (params) => http.get('/eval/answer-runs', { params })
  },

  // 配置化 Agent 工具（仅管理员）
  tools: {
    list: () => http.get('/agent-tools'),
    create: (d) => http.post('/agent-tools', d),
    update: (id, d) => http.put(`/agent-tools/${id}`, d),
    remove: (id) => http.delete(`/agent-tools/${id}`),
    setEnabled: (id, enabled) => http.patch(`/agent-tools/${id}/enabled`, { enabled }),
    test: (id, args) => http.post('/agent-tools/test', { id, arguments: args }),
    grants: (id) => http.get(`/agent-tools/${id}/grants`),
    setGrants: (id, d) => http.put(`/agent-tools/${id}/grants`, d)
  }
}

export default http
