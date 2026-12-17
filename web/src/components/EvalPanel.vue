<template>
  <div v-loading="loading" class="eval-panel">
    <div class="panel-head">
      <h3>检索评测</h3>
      <el-tag size="small" type="info">用例 {{ cases.length }} 道</el-tag>
      <el-button size="small" type="primary" :loading="running" @click="runAll">跑一轮评测</el-button>
      <el-button size="small" type="warning" plain :loading="answering" @click="runAnswerEval">跑回答层评测</el-button>
    </div>

    <el-alert type="info" :closable="false" show-icon class="tip">
      评测口径与线上预检索一致：同一检索服务、当前 RAG 配置的 TopK（结果里带口径快照）、
      不走追问改写与元数据过滤。<strong>改了检索参数就跑一轮</strong>，用数字回答"这次是变好还是变坏"。
      指标是检索层的：HitRate@K（应命中文档进 TopK 的比例）、MRR（首命中排名倒数均值）。
      <strong>回答层评测</strong>会调用大模型：固定检索证据让模型作答，先按关键词确定性判定、再由裁判模型判分，
      每道题烧两次模型调用，速度慢、有成本，确认检索层没退步再跑它。
    </el-alert>

    <!-- 用例列表 -->
    <div class="section-title">评测用例</div>
    <el-table :data="cases" size="small" stripe border>
      <el-table-column label="问题" min-width="280" show-overflow-tooltip prop="question" />
      <el-table-column label="知识库" width="150" show-overflow-tooltip>
        <template #default="{ row }">{{ kbName(row.knowledgeBaseId) }}</template>
      </el-table-column>
      <el-table-column label="应命中文档" width="140">
        <template #default="{ row }">{{ row.expectedDocIds.length }} 个（{{ row.expectedDocIds.join(', ') }}）</template>
      </el-table-column>
      <el-table-column label="关键词" min-width="140">
        <template #default="{ row }">
          <el-tag v-for="k in row.expectedKeywords" :key="k" size="small" effect="plain" class="kw-tag">{{ k }}</el-tag>
          <span v-if="!row.expectedKeywords.length" class="muted">—</span>
        </template>
      </el-table-column>
      <el-table-column label="备注" min-width="160" show-overflow-tooltip prop="note" />
      <el-table-column label="操作" width="130" fixed="right">
        <template #default="{ row }">
          <el-button size="small" text type="primary" @click="openEdit(row)">编辑</el-button>
          <el-popconfirm title="删除这道评测题？" @confirm="removeCase(row.id)">
            <template #reference><el-button size="small" text type="danger">删除</el-button></template>
          </el-popconfirm>
        </template>
      </el-table-column>
    </el-table>
    <el-button size="small" class="add-case" @click="openEdit(null)">新增用例</el-button>

    <!-- 评测历史 -->
    <div class="section-title">评测历史</div>
    <el-table :data="runs" size="small" stripe border>
      <el-table-column label="时间" width="160">
        <template #default="{ row }">{{ fmtTime(row.createdAt) }}</template>
      </el-table-column>
      <el-table-column label="TopK" width="70" prop="topK" />
      <el-table-column label="用例数" width="80" prop="caseCount" />
      <el-table-column label="HitRate@K" width="110">
        <template #default="{ row }">{{ (row.hitRate * 100).toFixed(1) }}%</template>
      </el-table-column>
      <el-table-column label="MRR" width="90">
        <template #default="{ row }">{{ row.mrr.toFixed(3) }}</template>
      </el-table-column>
      <el-table-column label="耗时" width="90">
        <template #default="{ row }">{{ row.durationMs }} ms</template>
      </el-table-column>
      <el-table-column label="明细" min-width="300">
        <template #default="{ row }">
          <el-popover v-for="d in row.details.filter(x => !x.hit)" :key="d.caseId" placement="top" :width="420">
            <template #reference>
              <el-tag size="small" type="danger" effect="plain" class="miss-tag">
                未命中 #{{ d.caseId }}
              </el-tag>
            </template>
            <div class="detail-box">
              <div><strong>问题：</strong>{{ d.question }}</div>
              <div><strong>缺：</strong>{{ d.missingDocIds.join(', ') || '—' }}</div>
              <div><strong>检索到：</strong>{{ d.retrievedDocIds.join(', ') || '（无）' }}</div>
            </div>
          </el-popover>
          <el-tag v-if="row.details.length && row.details.every(x => x.hit)" size="small" type="success" effect="plain">全部命中</el-tag>
        </template>
      </el-table-column>
    </el-table>

    <!-- 回答层评测历史 -->
    <div class="section-title">回答层评测历史</div>
    <el-table :data="answerRuns" size="small" stripe border>
      <el-table-column label="时间" width="160">
        <template #default="{ row }">{{ fmtTime(row.createdAt) }}</template>
      </el-table-column>
      <el-table-column label="模型" width="150" show-overflow-tooltip prop="model" />
      <el-table-column label="用例数" width="70" prop="caseCount" />
      <el-table-column label="关键词通过" width="100">
        <template #default="{ row }">{{ (row.keywordPassRate * 100).toFixed(0) }}%</template>
      </el-table-column>
      <el-table-column label="裁判通过" width="90">
        <template #default="{ row }">{{ (row.answerPassRate * 100).toFixed(0) }}%</template>
      </el-table-column>
      <el-table-column label="判分失败" width="80">
        <template #default="{ row }">
          <el-tag v-if="row.judgeErrorCount" size="small" type="warning" effect="plain">{{ row.judgeErrorCount }}</el-tag>
          <span v-else>0</span>
        </template>
      </el-table-column>
      <el-table-column label="耗时" width="100">
        <template #default="{ row }">{{ row.durationMs }} ms</template>
      </el-table-column>
      <el-table-column label="明细" min-width="280">
        <template #default="{ row }">
          <el-popover v-for="d in row.details.filter(x => x.verdict !== 'pass')" :key="d.caseId" placement="top" :width="460">
            <template #reference>
              <el-tag size="small" :type="d.verdict === 'fail' ? 'danger' : 'warning'" effect="plain" class="miss-tag">
                {{ d.verdict === 'fail' ? '未通过' : '判分失败' }} #{{ d.caseId }}
              </el-tag>
            </template>
            <div class="detail-box">
              <div><strong>问题：</strong>{{ d.question }}</div>
              <div v-if="d.missingKeywords?.length"><strong>缺关键词：</strong>{{ d.missingKeywords.join('、') }}</div>
              <div v-if="d.judgeReason"><strong>裁判理由：</strong>{{ d.judgeReason }}</div>
              <div v-if="d.error"><strong>错误：</strong>{{ d.error }}</div>
              <div v-if="d.answer"><strong>答案：</strong><span class="answer-text">{{ d.answer }}</span></div>
            </div>
          </el-popover>
          <el-tag v-if="row.details.length && row.details.every(x => x.verdict === 'pass')" size="small" type="success" effect="plain">全部通过</el-tag>
        </template>
      </el-table-column>
    </el-table>

    <!-- 用例编辑对话框 -->
    <el-dialog v-model="editing" :title="form.id ? '编辑用例' : '新增用例'" width="560px">
      <el-form label-width="100px">
        <el-form-item label="知识库">
          <el-select v-model="form.knowledgeBaseId" @change="changeKb" filterable style="width: 100%">
            <el-option v-for="k in kbOptions" :key="k.id" :label="k.name" :value="k.id" />
          </el-select>
        </el-form-item>
        <el-form-item label="问题">
          <el-input v-model="form.question" placeholder="按用户真实问法出题" />
        </el-form-item>
        <el-form-item label="应命中文档">
          <el-select v-model="form.expectedDocIds" multiple filterable style="width: 100%" placeholder="选这道题应该命中的文档">
            <el-option v-for="d in docOptions" :key="d.id" :label="d.fileName" :value="d.id" />
          </el-select>
        </el-form-item>
        <el-form-item label="期望关键词">
          <el-select v-model="form.expectedKeywords" multiple allow-create filterable default-first-option
            :reserve-keyword="false" style="width: 100%" placeholder="答案里应该出现的词，输完回车添加（最多 10 个，可选）">
          </el-select>
        </el-form-item>
        <el-form-item label="备注">
          <el-input v-model="form.note" placeholder="可选，记下出题意图" />
        </el-form-item>
      </el-form>
      <template #footer>
        <el-button @click="editing = false">取消</el-button>
        <el-button type="primary" :loading="saving" @click="save">保存</el-button>
      </template>
    </el-dialog>
  </div>
</template>

<script setup>
import { onMounted, ref, reactive } from 'vue'
import { ElMessage } from 'element-plus'
import { api } from '../api'

const loading = ref(false)
const running = ref(false)
const answering = ref(false)
const saving = ref(false)
const cases = ref([])
const runs = ref([])
const answerRuns = ref([])
const kbOptions = ref([])
const docOptions = ref([])
const editing = ref(false)
const form = reactive({ id: null, knowledgeBaseId: null, question: '', expectedDocIds: [], expectedKeywords: [], note: '' })

const fmtTime = (s) => (s ? new Date(s).toLocaleString('zh-CN', { hour12: false }) : '')
const kbName = (id) => kbOptions.value.find((k) => k.id === id)?.name || `库${id}`

async function load() {
  loading.value = true
  try {
    const [cs, rs, ars, kbs] = await Promise.all([
      api.eval.cases(), api.eval.runs({ page: 1, pageSize: 20 }),
      api.eval.answerRuns({ page: 1, pageSize: 20 }), api.kbs.list()
    ])
    cases.value = cs || []
    runs.value = rs?.items || []
    answerRuns.value = ars?.items || []
    kbOptions.value = kbs || []
  } catch (e) {
    ElMessage.error(e.message || '加载失败')
  } finally {
    loading.value = false
  }
}

// 选定知识库后拉该库文档清单，供"应命中文档"选择
function changeKb(kbId) {
  form.expectedDocIds = []
  loadDocs(kbId)
}

async function loadDocs(kbId) {
  docOptions.value = []
  if (!kbId) return
  try {
    const docs = await api.docs.list(kbId)
    if (kbId === form.knowledgeBaseId) docOptions.value = docs || []
  } catch (e) {
    if (kbId === form.knowledgeBaseId) ElMessage.error(e.message || '文档加载失败')
  }
}

function openEdit(row) {
  form.id = row?.id ?? null
  form.knowledgeBaseId = row?.knowledgeBaseId ?? null
  form.question = row?.question ?? ''
  form.expectedDocIds = row ? [...row.expectedDocIds] : []
  form.expectedKeywords = row ? [...(row.expectedKeywords ?? [])] : []
  form.note = row?.note ?? ''
  editing.value = true
  loadDocs(form.knowledgeBaseId)
}

async function save() {
  if (!form.knowledgeBaseId) return ElMessage.warning('先选知识库')
  if (!form.question.trim()) return ElMessage.warning('问题不能为空')
  if (!form.expectedDocIds.length) return ElMessage.warning('至少选一个应命中文档')
  if (form.expectedKeywords.length > 10) return ElMessage.warning('关键词最多 10 个')
  saving.value = true
  try {
    await api.eval.upsertCase({
      id: form.id, knowledgeBaseId: form.knowledgeBaseId,
      question: form.question.trim(), expectedDocIds: form.expectedDocIds,
      expectedKeywords: form.expectedKeywords, note: form.note || null
    })
    editing.value = false
    await load()
    ElMessage.success('已保存')
  } catch (e) {
    ElMessage.error(e.message || '保存失败')
  } finally {
    saving.value = false
  }
}

async function removeCase(id) {
  try {
    await api.eval.deleteCase(id)
    await load()
  } catch (e) {
    ElMessage.error(e.message || '删除失败')
  }
}

async function runAll() {
  if (!cases.value.length) return ElMessage.warning('先出几道题')
  running.value = true
  try {
    await api.eval.run({})
    await load()
    ElMessage.success('评测完成')
  } catch (e) {
    ElMessage.error(e.message || '评测失败')
  } finally {
    running.value = false
  }
}

async function runAnswerEval() {
  if (!cases.value.length) return ElMessage.warning('先出几道题')
  answering.value = true
  try {
    await api.eval.runAnswer({})
    await load()
    ElMessage.success('回答层评测完成')
  } catch (e) {
    ElMessage.error(e.message || '回答层评测失败')
  } finally {
    answering.value = false
  }
}

onMounted(load)
</script>

<style scoped>
.eval-panel { display: flex; flex-direction: column; gap: 14px; }
.panel-head { display: flex; align-items: center; gap: 12px; }
.panel-head h3 { margin: 0; font-size: 16px; }
.tip { margin: 0; }
.section-title { font-weight: 600; color: var(--el-text-color-primary); }
.add-case { width: 100%; border-style: dashed; }
.miss-tag { margin-right: 6px; cursor: pointer; }
.detail-box { font-size: 13px; line-height: 1.8; }
.kw-tag { margin-right: 4px; }
.muted { color: var(--el-text-color-placeholder); }
.answer-text { white-space: pre-wrap; word-break: break-all; }
</style>
