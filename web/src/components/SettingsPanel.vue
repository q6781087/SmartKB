<template>
  <div ref="settingsPanel" v-loading="loading" class="settings-panel">
    <div class="panel-head">
      <h3>RAG / Agent 运行时配置</h3>
      <el-tag size="small" type="info">配置版本 {{ effective?.version ?? '-' }}</el-tag>
      <el-button :icon="Refresh" size="small" text type="primary" @click="load">重新加载</el-button>
    </div>

    <el-alert type="info" :closable="false" show-icon class="tip">
      保存后<strong>立即对新问答生效</strong>，无需重启或重新发版（各实例最多 10 秒缓存延迟）。
      数据库连接串与 LLM / Rerank 的 ApiKey <strong>只走环境变量</strong>，不在此处配置。
      对话与嵌入模型均在「模型」页签配置。已有向量时，嵌入配置先保存为待应用值，重建成功后统一切换；期间继续使用原模型。
    </el-alert>

    <section class="runtime-overview" aria-labelledby="runtime-overview-title">
      <h4 id="runtime-overview-title" class="overview-title">当前运行配置</h4>
      <div class="runtime-models">
        <el-card v-for="model in runtimeModels" :key="model.kind" shadow="never" class="runtime-model-card">
          <template #header>
            <div class="runtime-card-head">
              <h5><el-icon><component :is="model.icon" /></el-icon>{{ model.title }}</h5>
              <el-button link type="primary" size="small" :aria-label="`查看${model.title}配置`"
                         @click="openModelConfig(model.kind)">查看配置<el-icon><ArrowRight /></el-icon></el-button>
            </div>
          </template>
          <div class="runtime-model-name">
            <strong>{{ model.name || '未配置' }}</strong>
            <el-tag size="small" type="info" effect="light" class="runtime-status-tag"
                    :class="{ 'runtime-status-tag--online': model.mode?.toLowerCase() === 'online',
                              'runtime-status-tag--local': isLocal(model.mode) }">{{ modeLabel(model.mode) }}</el-tag>
          </div>
          <dl class="runtime-details">
            <div>
              <dt>服务地址</dt>
              <dd class="runtime-endpoint">
                <span>{{ model.baseUrl || '未配置' }}</span>
                <el-button v-if="model.baseUrl" :icon="CopyDocument" text size="small"
                           :aria-label="`复制${model.title}服务地址`" :title="`复制${model.title}服务地址`"
                           @click="copyEndpoint(model.baseUrl)" />
              </dd>
            </div>
            <div v-if="model.kind === 'embedding'">
              <dt>向量维度</dt><dd><strong>{{ llmEffective?.embeddingDims ?? 1024 }}</strong> 维</dd>
            </div>
            <div>
              <dt>API Key</dt>
              <dd><el-tag size="small" :type="keyConfigured[model.kind] ? 'success' : isLocal(model.mode) ? 'info' : 'warning'"
                          effect="light" class="runtime-status-tag"
                          :class="keyConfigured[model.kind] ? 'runtime-status-tag--configured'
                            : isLocal(model.mode) ? 'runtime-status-tag--optional' : 'runtime-status-tag--missing'"
                          title="此标签仅表示密钥配置状态，服务是否可用请执行对应的模型测试">
                {{ keyConfigured[model.kind] ? '已配置' : isLocal(model.mode) ? '未配置（本地可选）' : '未配置' }}
              </el-tag></dd>
            </div>
          </dl>
          <div v-if="model.kind === 'embedding' && pendingEmbedding" class="pending-model"
               :class="{ 'pending-model--failed': rebuild?.status === 'failed' }">
            <div class="pending-model-head">
              <strong>待应用配置</strong>
              <el-tag size="small" :type="rebuild?.status === 'failed' ? 'danger' : 'warning'">
                {{ rebuildLabels[rebuild?.status] || '待重建' }}
              </el-tag>
            </div>
            <div class="pending-model-name">{{ pendingEmbedding.model }} · {{ modeLabel(pendingEmbedding.mode) }}</div>
            <div class="runtime-endpoint">
              <span>{{ pendingEmbedding.baseUrl }}</span>
              <el-button v-if="pendingEmbedding.baseUrl" :icon="CopyDocument" text size="small"
                         aria-label="复制待应用嵌入模型服务地址" title="复制待应用嵌入模型服务地址"
                         @click="copyEndpoint(pendingEmbedding.baseUrl)" />
            </div>
            <template v-if="['queued', 'running'].includes(rebuild?.status)">
              <p class="rebuild-count">已完成 {{ rebuild.completed }} / {{ rebuild.total }} 块</p>
              <el-progress :percentage="rebuildPercentage" :stroke-width="6" :show-text="false"
                           aria-label="嵌入模型重建进度" />
            </template>
            <p v-if="rebuild?.error" class="pending-model-error">{{ rebuild.error }}</p>
            <div class="pending-model-footer">
              <span>重建完成前，继续使用上方生效配置。</span>
              <el-button link type="primary" size="small" @click="openModelConfig('embedding')">查看重建详情</el-button>
            </div>
          </div>
        </el-card>
      </div>
      <div class="runtime-parameters" aria-label="当前 RAG 参数">
        <div class="runtime-parameter-group">
          <h5>检索</h5>
          <div class="runtime-parameter-values">
            <span>TopK <strong>{{ effective?.topK ?? '-' }}</strong></span>
            <span>候选池 <strong>{{ effective?.candidateTopK ?? '-' }}</strong></span>
            <span>混合检索 <strong>{{ yn(effective?.hybridEnabled) }}</strong></span>
            <span>元数据过滤 <strong>{{ yn(effective?.metadataFilterEnabled) }}</strong></span>
          </div>
        </div>
        <div class="runtime-parameter-group">
          <h5>重排</h5>
          <div class="runtime-parameter-values">
            <strong>{{ yn(effective?.rerankEnabled) }}</strong>
            <span v-if="effective?.rerankEnabled">{{ effective.rerankProvider }}</span>
          </div>
        </div>
        <div class="runtime-parameter-group">
          <h5>生成</h5>
          <div class="runtime-parameter-values">
            <span>温度 <strong>{{ effective?.temperature ?? '-' }}</strong></span>
            <span>最大输出 <strong>{{ effective?.maxOutputTokens ?? '-' }}</strong></span>
          </div>
        </div>
      </div>
    </section>

    <el-tabs v-model="activeGroup">
      <el-tab-pane v-for="g in groups" :key="g.key" :label="g.label" :name="g.key">
        <component
          :is="section.title ? 'el-card' : 'section'"
          v-for="section in sectionsOf(g.key)"
          :key="section.key"
          :shadow="section.title ? 'never' : undefined"
          :aria-label="section.title"
          :class="{ 'model-config-section': !!section.title }"
          :data-model-section="section.title ? section.key : undefined"
          :tabindex="section.title ? -1 : undefined"
        >
          <h4 v-if="section.title" class="model-group-title">{{ section.title }}</h4>
          <component
            :is="section.title ? 'div' : 'el-card'"
            v-for="item in section.items"
            :key="item.key"
            :shadow="section.title ? undefined : 'never'"
            class="item"
          >
            <div class="item-head">
              <div class="item-title">
                {{ item.label }}
                <el-tag size="small" :type="item.source === 'default' ? 'info' : 'warning'" effect="plain">
                  {{ item.source === 'pending' ? '待应用' : item.source === 'database' ? '已保存' : '默认值' }}
                </el-tag>
                <span v-if="item.updatedAt" class="updated">更新于 {{ fmtTime(item.updatedAt) }}</span>
              </div>
              <code class="key">{{ item.key }}</code>
            </div>

            <div class="item-body">
              <el-switch v-if="item.type === 'bool'" v-model="form[item.key]" />
              <el-select v-else-if="item.type === 'enum'" v-model="form[item.key]" class="compact-control"
                         :class="{ 'model-mode-control': item.key === 'llm.chat.mode' || item.key === 'llm.embedding.mode' }">
                <el-option v-for="opt in enumOptions[item.key] || []" :key="opt.value"
                           :label="opt.label" :value="opt.value" />
              </el-select>
              <el-input v-else-if="item.key === 'rag.system_prompt'" v-model="form[item.key]"
                        type="textarea" :rows="10" resize="vertical" />
              <el-input v-else-if="item.type === 'int' || item.type === 'number'"
                        v-model="form[item.key]" type="number" :step="item.type === 'number' ? 0.1 : 1"
                        :disabled="item.key === 'llm.embedding.dims'"
                        class="compact-control" placeholder="留空恢复默认值" />
              <el-input v-else v-model="form[item.key]" class="text-control" />
              <span class="desc">{{ item.description }}</span>
            </div>
          </component>
          <div v-if="g.key === 'llm'" class="model-tools">
            <el-tag :type="keyConfigured[section.key] ? 'success' : 'info'" size="small">
              API Key：{{ keyConfigured[section.key] ? '已配置' : '未配置（本地服务可不配置）' }}
            </el-tag>
            <el-button :loading="modelTests[section.key].loading" :disabled="modelTests[section.key].loading"
                       :icon="section.key === 'embedding' ? Connection : ChatDotRound"
                       class="model-test-button" :class="`model-test-button--${section.key}`"
                       @click="testModel(section.key)">
              {{ section.key === 'embedding' ? '测试向量化' : '测试对话' }}
            </el-button>
          </div>
          <div v-if="g.key === 'llm' && modelTests[section.key].result" class="model-test-result" role="status" aria-live="polite">
            <el-alert :title="modelTests[section.key].result.message"
                      :type="modelTests[section.key].result.success ? 'success' : 'error'" :closable="false" show-icon />
            <p class="model-test-details">
              测试模型：{{ modelTests[section.key].snapshot.model }} ·
              {{ modeLabel(modelTests[section.key].snapshot.mode) }} ·
              耗时 {{ modelTests[section.key].result.elapsedMs }} ms ·
              {{ fmtTime(modelTests[section.key].completedAt) }}
            </p>
            <p class="model-test-details">测试地址：{{ modelTests[section.key].snapshot.baseUrl }}</p>
            <p v-if="isTestStale(section.key)" class="model-test-stale">当前参数已变更，此结果对应上一次测试，请重新测试。</p>
            <p class="model-test-details">测试不会保存配置、切换生效模型或触发向量重建。</p>
          </div>
        </component>
        <el-alert v-if="g.key === 'llm' && rebuild" :type="rebuild.status === 'failed' ? 'error' : 'info'"
                  :closable="false" class="tip">
          嵌入模型：{{ rebuildLabels[rebuild.status] || rebuild.status }}
          <span v-if="['queued', 'running', 'completed'].includes(rebuild.status)">（{{ rebuild.completed }} / {{ rebuild.total }} 块）</span>
          <p v-if="rebuild.error">{{ rebuild.error }}</p>
          <div v-if="['pending', 'failed'].includes(rebuild.status)" class="model-tools">
            <el-button type="primary" :loading="rebuilding" :disabled="dirtyCount > 0" @click="startRebuild">
              {{ rebuild.status === 'failed' ? '重试重建并应用' : '重建并应用' }}
            </el-button>
            <el-button :disabled="dirtyCount > 0 || rebuilding" @click="cancelPending">放弃待应用配置</el-button>
          </div>
        </el-alert>
        <p v-if="g.key === 'llm'" class="model-hint">
          对话配置保存后对新请求生效。Local / Online 分别使用本地或在线服务，密钥由部署环境注入。
          嵌入维度固定为 1024；切换嵌入模型需要重新生成已有分块的向量，成功前不会替换旧向量。
        </p>
      </el-tab-pane>
    </el-tabs>

    <div class="actions">
      <el-button :icon="Check" type="primary" :disabled="dirtyCount === 0" :loading="saving" @click="save">
        保存修改<span v-if="dirtyCount">（{{ dirtyCount }} 项）</span>
      </el-button>
      <el-button :icon="Back" :disabled="dirtyCount === 0" @click="load">放弃修改</el-button>
      <el-button :icon="RefreshLeft" type="danger" plain :loading="saving" @click="reset">恢复全部默认值</el-button>
    </div>

  </div>
</template>

<script setup>
import { ArrowRight, Back, ChatDotRound, Check, Connection, CopyDocument, Refresh, RefreshLeft } from '@element-plus/icons-vue'
import { computed, nextTick, onBeforeUnmount, onMounted, reactive, ref } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { api } from '../api'

const groups = [
  { key: 'llm', label: '模型' },
  { key: 'prompt', label: '提示词' },
  { key: 'retrieval', label: '检索' },
  { key: 'rerank', label: '重排' },
  { key: 'generation', label: '生成' }
]

const modelModeOptions = [
  { label: 'Local（本地 Ollama / Foundry Local）', value: 'Local' },
  { label: 'Online（在线 OpenAI 兼容接口）', value: 'Online' }
]

const enumOptions = {
  'llm.embedding.mode': modelModeOptions,
  'llm.chat.mode': modelModeOptions,
  'rag.rerank_provider': [
    { label: 'Heuristic（零依赖，默认）', value: 'Heuristic' },
    { label: 'Api（外部 rerank 模型）', value: 'Api' }
  ]
}

const loading = ref(false)
const saving = ref(false)
const items = ref([])
const effective = ref(null)
const llmEffective = ref(null)
const activeGroup = ref('llm')
const form = reactive({})
const original = {}
const rebuild = ref(null)
const keyConfigured = reactive({ chat: false, embedding: false })
const modelTests = reactive({
  chat: { loading: false, result: null, snapshot: null, completedAt: '' },
  embedding: { loading: false, result: null, snapshot: null, completedAt: '' }
})
const rebuilding = ref(false)
const rebuildLabels = { pending: '待重建', queued: '已排队', running: '重建中', failed: '重建失败', completed: '已应用', cancelled: '已放弃' }
let rebuildPoll
let pollInFlight = false

// 概览只读服务端已激活的配置，不能跟随尚未保存的表单值变化。
const runtimeModels = computed(() => [
  { kind: 'chat', title: '对话模型', icon: ChatDotRound,
    name: llmEffective.value?.chatModel, mode: llmEffective.value?.chatMode, baseUrl: llmEffective.value?.chatBaseUrl },
  { kind: 'embedding', title: '嵌入模型（向量化）', icon: Connection,
    name: llmEffective.value?.embeddingModel, mode: llmEffective.value?.embeddingMode, baseUrl: llmEffective.value?.embeddingBaseUrl }
])

const pendingEmbedding = computed(() => {
  if (!['pending', 'queued', 'running', 'failed'].includes(rebuild.value?.status)) return null
  const pending = Object.fromEntries(items.value.filter(i => i.source === 'pending').map(i => [i.key, i.value]))
  if (!pending['llm.embedding.model']) return null
  return { model: pending['llm.embedding.model'], mode: pending['llm.embedding.mode'], baseUrl: pending['llm.embedding.base_url'] }
})
const rebuildPercentage = computed(() => rebuild.value?.total > 0
  ? Math.max(0, Math.min(100, Math.round(rebuild.value.completed / rebuild.value.total * 100))) : 0)
const isLocal = mode => mode?.toLowerCase() === 'local'
const modeLabel = mode => isLocal(mode) ? '本地 · Local' : mode?.toLowerCase() === 'online' ? '在线 · Online' : '模式未配置'

async function copyEndpoint(value) {
  try { await navigator.clipboard.writeText(value); ElMessage.success('服务地址已复制') }
  catch { ElMessage.error('复制失败，请手动选择服务地址复制') }
}

async function openModelConfig(kind) {
  activeGroup.value = 'llm'
  await nextTick()
  const section = settingsPanel.value?.querySelector(`[data-model-section="${kind}"]`)
  if (!section) return
  section.scrollIntoView({ block: 'start', behavior: window.matchMedia('(prefers-reduced-motion: reduce)').matches ? 'instant' : 'smooth' })
  section.focus({ preventScroll: true })
}

const itemsOf = (group) => items.value.filter((i) => i.group === group)

function sectionsOf(group) {
  const groupItems = itemsOf(group)
  if (group !== 'llm') return [{ key: group, items: groupItems }]
  return [
    { key: 'chat', title: '对话模型配置', items: groupItems.filter(i => i.key.startsWith('llm.chat.')) },
    { key: 'embedding', title: '嵌入模型配置（向量化）', items: groupItems.filter(i => i.key.startsWith('llm.embedding.')) }
  ]
}

const yn = (v) => (v == null ? '-' : v ? '开启' : '关闭')
const fmtTime = (s) => (s ? s.replace('T', ' ').slice(0, 19) : '')

const isDirty = (item) =>
  String(original[item.key] ?? '') !== String(form[item.key] ?? '')

const dirtyCount = computed(() => items.value.filter(isDirty).length)

async function load({ silent = false } = {}) {
  if (!silent) loading.value = true
  try {
    const res = await api.settings.list()
    effective.value = res.effective || null
    llmEffective.value = res.llm || null
    rebuild.value = res.embeddingRebuild || null
    keyConfigured.chat = !!res.chatKeyConfigured
    keyConfigured.embedding = !!res.embeddingKeyConfigured
    // 轮询静默更新概览，不闪烁遮罩，也不覆盖请求期间用户刚开始编辑的表单。
    if (!silent || dirtyCount.value === 0) {
      items.value = res.items || []
      for (const item of items.value) {
        form[item.key] = item.value
        original[item.key] = item.value
      }
    }
  } finally {
    if (!silent) loading.value = false
  }
}

function normalize(item, raw) {
  if (item.type !== 'int' && item.type !== 'number') return raw
  if (raw === '' || raw === null || raw === undefined) return null
  const n = Number(raw)
  if (Number.isNaN(n)) throw new Error(`${item.label} 必须是数字`)
  if (item.type === 'int' && !Number.isInteger(n)) throw new Error(`${item.label} 必须是整数`)
  return n
}

async function save() {
  const payload = {}
  try {
    for (const item of items.value) {
      if (isDirty(item)) payload[item.key] = normalize(item, form[item.key])
    }
  } catch (e) {
    ElMessage.error(e.message)
    return
  }
  if (Object.keys(payload).length === 0) return

  saving.value = true
  try {
    const res = await api.settings.update(payload)
    ElMessage.success(res?.message || '配置已保存，后续问答立即生效')
    await load()
  } catch (e) {
    ElMessage.error(e.message)
  } finally {
    saving.value = false
  }
}

async function reset() {
  const confirmed = await ElMessageBox.confirm(
    '将恢复提示词、模型及其他配置的默认值。如果嵌入模型发生变化，需要重建成功后才会应用。确定继续？',
    '恢复默认值', { type: 'warning' }
  ).then(() => true).catch(() => false)
  if (!confirmed) return
  saving.value = true
  try {
    await api.settings.reset()
    ElMessage.success('已恢复默认配置')
    await load()
  } catch (e) {
    ElMessage.error(e.message)
  } finally {
    saving.value = false
  }
}

function modelTestInput(kind) {
  const prefix = `llm.${kind}.`
  return { kind, mode: form[prefix + 'mode'], baseUrl: form[prefix + 'base_url'], model: form[prefix + 'model'],
    ...(kind === 'embedding' ? { dimensions: 1024 } : {}) }
}

function isTestStale(kind) {
  return modelTests[kind].snapshot && JSON.stringify(modelTests[kind].snapshot) !== JSON.stringify(modelTestInput(kind))
}

async function testModel(kind) {
  const state = modelTests[kind]
  if (state.loading) return
  state.loading = true
  state.result = null
  state.snapshot = modelTestInput(kind)
  const startedAt = performance.now()
  try {
    const result = await api.settings.testModel(state.snapshot)
    state.result = { ...result, elapsedMs: result.elapsedMs ?? Math.round(performance.now() - startedAt) }
  } catch (e) {
    const label = kind === 'chat' ? '对话' : '嵌入'
    state.result = { success: false, message: e.message.startsWith(`${label}测试失败`)
      ? e.message : `${label}测试失败：${e.message}`, elapsedMs: Math.round(performance.now() - startedAt) }
  } finally {
    state.completedAt = new Date().toLocaleString('sv-SE')
    state.loading = false
  }
}

async function startRebuild() {
  const confirmed = await ElMessageBox.confirm('将为所有已有分块生成新向量。完成前继续使用原模型，失败可重试。确定开始？',
    '重建并应用嵌入模型', { type: 'warning' }).then(() => true).catch(() => false)
  if (!confirmed) return
  rebuilding.value = true
  try { await api.settings.rebuildEmbedding(); await load() }
  catch (e) { ElMessage.error(e.message) }
  finally { rebuilding.value = false }
}

async function cancelPending() {
  try { await api.settings.cancelEmbedding(); await load() }
  catch (e) { ElMessage.error(e.message) }
}

onMounted(async () => {
  await load()
  rebuildPoll = setInterval(async () => {
    if (!['queued', 'running'].includes(rebuild.value?.status) || dirtyCount.value > 0 || saving.value || loading.value || pollInFlight) return
    pollInFlight = true
    try { await load({ silent: true }) } catch { /* 下次轮询重试 */ }
    finally { pollInFlight = false }
  }, 3000)
})

const settingsPanel = ref(null)
onBeforeUnmount(() => clearInterval(rebuildPoll))
</script>

<style scoped>
.settings-panel { width: 100%; min-width: 0; container-type: inline-size; }
.panel-head { display: flex; flex-wrap: wrap; align-items: center; gap: 12px; margin-bottom: 14px; }
.panel-head h3 { margin: 0; flex: 1 1 220px; }
.tip { margin-bottom: 14px; }
.runtime-overview { margin-bottom: 20px; }
.overview-title { margin: 0 0 12px; font-size: 14px; font-weight: 600; }
.runtime-models { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 14px; }
.runtime-model-card { min-width: 0; }
.runtime-model-card :deep(.el-card__header) { padding: 12px 16px; }
.runtime-model-card :deep(.el-card__body) { padding: 16px; }
.runtime-card-head { display: flex; flex-wrap: wrap; align-items: center; justify-content: space-between; gap: 8px; }
.runtime-card-head h5 { display: flex; align-items: center; gap: 8px; margin: 0; font-size: 14px; font-weight: 600; }
.runtime-card-head h5 .el-icon { color: var(--el-color-primary); font-size: 18px; }
.runtime-model-name { display: grid; grid-template-columns: minmax(0, 1fr) auto; align-items: start; gap: 10px; margin-bottom: 14px; }
.runtime-model-name > strong { min-width: 0; font-size: 20px; line-height: 1.4; overflow-wrap: anywhere; }
.runtime-model-name > .runtime-status-tag { justify-self: end; align-self: start; white-space: nowrap; }
.runtime-status-tag { height: 24px; padding: 0 8px; font-weight: 600;
  color: var(--runtime-tag-color, var(--el-text-color-regular));
  background-color: var(--runtime-tag-bg, var(--el-fill-color-light));
  border-color: var(--runtime-tag-border, var(--el-border-color)); }
.runtime-status-tag--online { --runtime-tag-color: #1d4ed8; --runtime-tag-bg: #eff6ff; --runtime-tag-border: #bfdbfe; }
.runtime-status-tag--local { --runtime-tag-color: #6d28d9; --runtime-tag-bg: #f5f3ff; --runtime-tag-border: #ddd6fe; }
.runtime-status-tag--configured { --runtime-tag-color: #166534; --runtime-tag-bg: #f0fdf4; --runtime-tag-border: #bbf7d0; }
.runtime-status-tag--optional { --runtime-tag-color: #475569; --runtime-tag-bg: #f1f5f9; --runtime-tag-border: #cbd5e1; }
.runtime-status-tag--missing { --runtime-tag-color: #92400e; --runtime-tag-bg: #fffbeb; --runtime-tag-border: #fde68a; }
.runtime-details { display: grid; gap: 10px; margin: 0; font-size: 13px; }
.runtime-details > div { display: grid; grid-template-columns: 72px minmax(0, 1fr); align-items: start; gap: 8px; }
.runtime-details dt { color: var(--el-text-color-secondary); line-height: 24px; }
.runtime-details dd { min-width: 0; margin: 0; line-height: 24px; }
.pending-model-head .el-tag { color: var(--el-text-color-regular); }
.runtime-endpoint { display: flex; align-items: flex-start; gap: 6px; min-width: 0; font-size: 13px; }
.runtime-endpoint > span { min-width: 0; overflow-wrap: anywhere; line-height: 24px; }
.runtime-endpoint > .el-button { flex-shrink: 0; padding: 4px; }
.pending-model { margin-top: 16px; padding: 12px; border: 1px solid var(--el-color-warning-light-7); border-radius: 4px; background: var(--el-color-warning-light-9); font-size: 13px; }
.pending-model--failed { border-color: var(--el-color-danger-light-7); background: var(--el-color-danger-light-9); }
.pending-model-head { display: flex; flex-wrap: wrap; align-items: center; gap: 10px; margin-bottom: 8px; }
.pending-model-name { margin-bottom: 4px; overflow-wrap: anywhere; }
.pending-model-footer { display: flex; align-items: center; flex-wrap: wrap; justify-content: space-between; gap: 8px; margin-top: 10px; color: var(--el-text-color-regular); font-size: 12px; }
.pending-model-error { margin: 8px 0; color: var(--el-color-danger-dark-2); line-height: 1.6; }
.rebuild-count { margin: 8px 0; color: var(--el-text-color-regular); }
.runtime-parameters { display: grid; grid-template-columns: 1.6fr 0.7fr 1fr; gap: 0; margin-top: 12px; padding: 14px 16px; background: var(--el-fill-color-blank); border: 1px solid var(--el-border-color-light); border-radius: 4px; }
.runtime-parameter-group { min-width: 0; }
.runtime-parameter-group + .runtime-parameter-group { border-left: 1px solid var(--el-border-color-lighter); margin-left: 16px; padding-left: 16px; }
.runtime-parameter-group h5 { margin: 0 0 8px; font-size: 13px; color: var(--el-text-color-secondary); font-weight: 500; }
.runtime-parameter-values { display: flex; align-items: center; flex-wrap: wrap; gap: 6px 16px; font-size: 13px; line-height: 22px; }
.runtime-parameter-values > span { white-space: nowrap; }
.runtime-parameter-values strong { font-weight: 600; }
.model-config-section { min-width: 0; margin-bottom: 10px; }
.model-config-section:focus-visible { outline: 2px solid var(--el-color-primary); outline-offset: 3px; }
.model-config-section { scroll-margin-top: 20px; }
.model-tools { display: flex; flex-wrap: wrap; align-items: center; gap: 12px; margin-top: 16px; }
.model-test-button.el-button {
  --el-button-text-color: var(--model-test-color);
  --el-button-bg-color: transparent;
  --el-button-border-color: var(--model-test-border);
  --el-button-hover-text-color: var(--model-test-hover-color);
  --el-button-hover-bg-color: transparent;
  --el-button-hover-border-color: var(--model-test-color);
  --el-button-active-text-color: var(--model-test-hover-color);
  --el-button-active-bg-color: transparent;
  --el-button-active-border-color: var(--model-test-color);
  --el-button-disabled-text-color: var(--model-test-color);
  --el-button-disabled-bg-color: transparent;
  --el-button-disabled-border-color: var(--model-test-border);
  font-weight: 600;
}
.model-test-button--chat { --model-test-color: #1d4ed8; --model-test-hover-color: #1e40af; --model-test-border: #93c5fd; }
.model-test-button--embedding { --model-test-color: #6d28d9; --model-test-hover-color: #5b21b6; --model-test-border: #c4b5fd; }
.model-test-button :deep(.el-icon) { font-size: 16px; }
.model-test-button:focus-visible { outline: 2px solid var(--model-test-color); outline-offset: 2px; }
.model-test-button.is-loading::before { background-color: transparent; }
.model-test-result { margin-top: 12px; }
.model-test-details { margin: 6px 0 0; color: var(--el-text-color-regular); font-size: 12px; line-height: 1.6; overflow-wrap: anywhere; }
.model-test-stale { margin: 6px 0 0; color: var(--el-color-warning-dark-2); font-size: 12px; line-height: 1.6; }
.model-group-title { margin: 0 0 16px; padding-bottom: 12px; border-bottom: 1px solid var(--el-border-color-lighter); color: var(--el-text-color-primary); font-size: 14px; font-weight: 600; }
.model-config-section .item { margin-bottom: 0; }
.model-config-section .item + .item { margin-top: 20px; padding-top: 20px; border-top: 1px solid var(--el-border-color-lighter); }
.model-hint { margin: 12px 0; color: var(--el-text-color-secondary); font-size: 12px; line-height: 1.6; }
.item { min-width: 0; margin-bottom: 10px; }
.item-head { display: flex; flex-wrap: wrap; gap: 8px; justify-content: space-between; align-items: center; margin-bottom: 8px; }
.item-title { display: flex; flex-wrap: wrap; min-width: 0; align-items: center; gap: 8px; font-weight: 600; }
.key { min-width: 0; max-width: 100%; overflow-wrap: anywhere; color: #909399; font-size: 12px; background: #f5f7fa; padding: 2px 6px; border-radius: 3px; }
.updated { color: #c0c4cc; font-size: 11px; font-weight: 400; }
.item-body { display: flex; align-items: flex-start; gap: 14px; flex-wrap: wrap; }
.compact-control { width: 220px; max-width: 100%; }
.model-mode-control { width: 320px; }
.text-control { width: 320px; max-width: 100%; }
.desc { color: #909399; font-size: 12px; line-height: 20px; padding-top: 6px; flex: 1 1 240px; min-width: 0; overflow-wrap: anywhere; }
.actions { margin: 16px 0; display: flex; flex-wrap: wrap; gap: 8px; }
.actions .el-button { margin-left: 0; }
@container (max-width: 900px) {
  .runtime-models { grid-template-columns: minmax(0, 1fr); }
}
@container (max-width: 650px) {
  .runtime-parameters { grid-template-columns: minmax(0, 1fr); }
  .runtime-parameter-group + .runtime-parameter-group { border-left: 0; border-top: 1px solid var(--el-border-color-lighter); margin: 12px 0 0; padding: 12px 0 0; }
}
@container (max-width: 480px) {
  .runtime-model-name { grid-template-columns: minmax(0, 1fr); }
  .runtime-model-name > .runtime-status-tag { justify-self: start; }
  .actions .el-button { flex: 1 1 100%; }
}
</style>
