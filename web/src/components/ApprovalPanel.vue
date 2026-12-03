<template>
  <div v-loading="loading" class="approval-panel">
    <div class="panel-head">
      <h3>工具审批记录</h3>
      <el-tag size="small" type="info">今日 {{ todayCount }} 次 · 未批准 {{ todayDenied }} 次</el-tag>
      <el-button size="small" text type="primary" @click="load(page)">刷新</el-button>
    </div>

    <el-alert type="info" :closable="false" show-icon class="tip">
      记录每一次工具调用审批的<strong>结算结果</strong>：批准、拒绝、超时、断开、撤销。
      与操作审计分开——审批走 SignalR，不经过 HTTP 审计过滤器。摘要来自确认弹窗，不含密钥与接口地址。
    </el-alert>

    <div class="filters">
      <el-select v-model="filters.decision" placeholder="全部结果" clearable
                 style="width: 140px" @change="load(1)">
        <el-option v-for="d in decisions" :key="d.value" :label="d.label" :value="d.value" />
      </el-select>
      <el-select v-model="filters.days" style="width: 120px" @change="load(1)">
        <el-option :value="1" label="近 1 天" />
        <el-option :value="7" label="近 7 天" />
        <el-option :value="30" label="近 30 天" />
        <el-option :value="90" label="近 90 天" />
      </el-select>
      <el-input v-model="filters.keyword" placeholder="用户 / 工具 / 参数摘要" clearable
                style="width: 260px" @keyup.enter="load(1)" @clear="load(1)" />
      <el-button type="primary" @click="load(1)">查询</el-button>
    </div>

    <el-table :data="rows" size="small" stripe border>
      <el-table-column label="时间" width="160">
        <template #default="{ row }">{{ fmtTime(row.createdAt) }}</template>
      </el-table-column>
      <el-table-column label="审批人" width="140" show-overflow-tooltip>
        <template #default="{ row }">{{ row.userName || (row.userId ? `用户${row.userId}` : '匿名') }}</template>
      </el-table-column>
      <el-table-column label="工具" width="140" show-overflow-tooltip prop="toolName" />
      <el-table-column label="参数摘要" min-width="260" show-overflow-tooltip prop="summary" />
      <el-table-column label="结果" width="110">
        <template #default="{ row }">
          <el-tag size="small" effect="plain" :type="decisionType(row.decision)">
            {{ decisionLabels[row.decision] || row.decision }}
          </el-tag>
        </template>
      </el-table-column>
      <el-table-column label="会话" width="110">
        <template #default="{ row }">{{ row.sessionId || '—' }}</template>
      </el-table-column>
      <el-table-column label="请求编号" min-width="180" show-overflow-tooltip prop="requestId" />
    </el-table>

    <el-pagination class="pager" background layout="total, sizes, prev, pager, next"
                   :total="total" :current-page="page" :page-size="pageSize"
                   :page-sizes="[20, 50, 100]"
                   @current-change="load" @size-change="onSizeChange" />
  </div>
</template>

<script setup>
import { onMounted, reactive, ref } from 'vue'
import { ElMessage } from 'element-plus'
import { api } from '../api'

const decisions = [
  { value: 'approved', label: '批准' },
  { value: 'rejected', label: '拒绝' },
  { value: 'timeout', label: '超时' },
  { value: 'disconnected', label: '断开' },
  { value: 'revoked', label: '撤销' }
]
const decisionLabels = Object.fromEntries(decisions.map((d) => [d.value, d.label]))
const decisionType = (d) => (d === 'approved' ? 'success' : d === 'rejected' ? 'danger' : 'warning')

const loading = ref(false)
const rows = ref([])
const total = ref(0)
const page = ref(1)
const pageSize = ref(20)
const todayCount = ref(0)
const todayDenied = ref(0)
const filters = reactive({ decision: '', days: 30, keyword: '' })

const fmtTime = (s) => (s ? new Date(s).toLocaleString('zh-CN', { hour12: false }) : '')

function onSizeChange(size) {
  pageSize.value = size
  load(1)
}

async function load(p = 1) {
  loading.value = true
  const params = { page: p, pageSize: pageSize.value }
  if (filters.decision) params.decision = filters.decision
  if (filters.keyword?.trim()) params.keyword = filters.keyword.trim()
  params.from = new Date(Date.now() - filters.days * 86400000).toISOString()

  try {
    const res = await api.audit.approvals(params)
    rows.value = res.items || []
    total.value = res.total || 0
    page.value = res.page || p
    todayCount.value = res.todayCount || 0
    todayDenied.value = res.todayDenied || 0
  } catch (e) {
    ElMessage.error(e.message)
  } finally {
    loading.value = false
  }
}

onMounted(() => load(1))
</script>

<style scoped>
.approval-panel { max-width: 1300px; }
.panel-head { display: flex; align-items: center; gap: 12px; margin-bottom: 14px; }
.panel-head h3 { margin: 0; flex: 1; }
.tip { margin-bottom: 14px; }
.filters { display: flex; gap: 8px; flex-wrap: wrap; margin-bottom: 14px; }
.pager { margin-top: 14px; justify-content: flex-end; }
</style>
