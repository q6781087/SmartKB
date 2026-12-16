<template>
  <div class="admin-page">
    <el-container class="admin-layout">
      <el-aside
        :width="isCollapsed ? '64px' : '232px'"
        class="admin-sidebar"
        :class="{ 'admin-sidebar--collapsed': isCollapsed }"
      >
        <header class="sidebar-header">
          <router-link to="/chat" class="sidebar-brand" aria-label="SmartKB，返回问答">
            <img src="/smartkb.svg" width="34" height="34" alt="" />
            <span v-if="!isCollapsed" class="sidebar-brand-copy">
              <strong>SmartKB</strong>
              <span>管理后台</span>
            </span>
          </router-link>
          <el-tooltip :content="isCollapsed ? '展开侧栏' : '收起侧栏'" placement="right">
            <el-button
              text
              class="sidebar-toggle"
              :aria-label="isCollapsed ? '展开侧栏' : '收起侧栏'"
              :aria-expanded="!isCollapsed"
              aria-controls="admin-navigation"
              @click="toggleSidebar"
            >
              <el-icon><DArrowRight v-if="isCollapsed" /><DArrowLeft v-else /></el-icon>
            </el-button>
          </el-tooltip>
        </header>

        <nav id="admin-navigation" class="sidebar-navigation" aria-label="管理后台导航">
          <el-menu
            ref="menu"
            :default-active="tab"
            :default-openeds="openedGroups"
            :collapse="isCollapsed"
            :collapse-transition="false"
            popper-class="admin-submenu-popup"
            class="admin-menu"
            @select="selectMenu"
            @open="rememberOpen"
            @close="rememberClose"
            @keydown.capture="onMenuKeydown"
          >
            <el-sub-menu index="basic" data-menu-index="basic" aria-label="基础管理" tabindex="0" @click="openCollapsedGroup('basic')">
              <template #title>
                <el-icon><Grid /></el-icon>
                <span>基础管理</span>
              </template>
              <el-menu-item index="users" data-menu-index="users" data-menu-group="basic" aria-label="用户管理" @keydown.capture="onMenuKeydown">
                <el-icon><User /></el-icon>
                <template #title>用户管理</template>
              </el-menu-item>
              <el-menu-item index="roles" data-menu-index="roles" data-menu-group="basic" aria-label="角色管理" @keydown.capture="onMenuKeydown">
                <el-icon><Key /></el-icon>
                <template #title>角色管理</template>
              </el-menu-item>
              <el-menu-item index="kbs" data-menu-index="kbs" data-menu-group="basic" aria-label="知识库管理" @keydown.capture="onMenuKeydown">
                <el-icon><Reading /></el-icon>
                <template #title>知识库管理</template>
              </el-menu-item>
            </el-sub-menu>
            <el-sub-menu v-if="auth.isAdmin" index="system" data-menu-index="system" class="system-menu-group" aria-label="系统管理" tabindex="0" @click="openCollapsedGroup('system')">
              <template #title>
                <el-icon><Operation /></el-icon>
                <span>系统管理</span>
              </template>
              <el-menu-item index="tools" data-menu-index="tools" data-menu-group="system" aria-label="工具注册表" @keydown.capture="onMenuKeydown">
                <el-icon><Share /></el-icon>
                <template #title>工具注册表</template>
              </el-menu-item>
              <el-menu-item index="usage" data-menu-index="usage" data-menu-group="system" aria-label="AI 观测" @keydown.capture="onMenuKeydown">
                <el-icon><Histogram /></el-icon>
                <template #title>AI 观测</template>
              </el-menu-item>
              <el-menu-item index="eval" data-menu-index="eval" data-menu-group="system" aria-label="检索评测" @keydown.capture="onMenuKeydown">
                <el-icon><List /></el-icon>
                <template #title>检索评测</template>
              </el-menu-item>
              <el-menu-item index="settings" data-menu-index="settings" data-menu-group="system" aria-label="RAG 配置" @keydown.capture="onMenuKeydown">
                <el-icon><Setting /></el-icon>
                <template #title>RAG 配置</template>
              </el-menu-item>
              <el-menu-item index="audit" data-menu-index="audit" data-menu-group="system" aria-label="审计日志" @keydown.capture="onMenuKeydown">
                <el-icon><Document /></el-icon>
                <template #title>审计日志</template>
              </el-menu-item>
              <el-menu-item index="approvals" data-menu-index="approvals" data-menu-group="system" aria-label="工具审批记录" @keydown.capture="onMenuKeydown">
                <el-icon><Stamp /></el-icon>
                <template #title>工具审批记录</template>
              </el-menu-item>
            </el-sub-menu>
          </el-menu>
        </nav>

        <footer class="sidebar-footer">
          <el-tooltip content="返回问答" placement="right" :disabled="!isCollapsed">
            <el-button text type="primary" class="sidebar-back" aria-label="返回问答" @click="$router.push('/chat')">
              <el-icon><Back /></el-icon>
              <span v-if="!isCollapsed">返回问答</span>
            </el-button>
          </el-tooltip>
        </footer>
      </el-aside>
      <el-main class="admin-content">
        <UsersPanel v-if="tab === 'users'" />
        <RolesPanel v-else-if="tab === 'roles'" />
        <ToolsPanel v-else-if="tab === 'tools' && auth.isAdmin" />
        <UsagePanel v-else-if="tab === 'usage' && auth.isAdmin" />
        <SettingsPanel v-else-if="tab === 'settings' && auth.isAdmin" />
        <AuditPanel v-else-if="tab === 'audit' && auth.isAdmin" />
        <ApprovalPanel v-else-if="tab === 'approvals' && auth.isAdmin" />
        <EvalPanel v-else-if="tab === 'eval' && auth.isAdmin" />
        <KbPanel v-else />
      </el-main>
    </el-container>
  </div>
</template>

<script setup>
import { nextTick, onMounted, ref } from 'vue'
import { Back, DArrowLeft, DArrowRight, Document, Grid, Histogram, Key, List, Operation, Reading, Setting, Share, Stamp, User } from '@element-plus/icons-vue'
import { useAuthStore } from '../stores/auth'
import UsersPanel from '../components/UsersPanel.vue'
import RolesPanel from '../components/RolesPanel.vue'
import KbPanel from '../components/KbPanel.vue'
import ToolsPanel from '../components/ToolsPanel.vue'
import UsagePanel from '../components/UsagePanel.vue'
import SettingsPanel from '../components/SettingsPanel.vue'
import AuditPanel from '../components/AuditPanel.vue'
import ApprovalPanel from '../components/ApprovalPanel.vue'
import EvalPanel from '../components/EvalPanel.vue'

const sidebarStorageKey = 'smartkb.admin.sidebar'

function readSidebarPreferences() {
  const defaults = {
    collapsed: window.matchMedia('(max-width: 768px)').matches,
    openedGroups: ['basic', 'system']
  }
  try {
    const saved = JSON.parse(window.localStorage.getItem(sidebarStorageKey))
    return {
      collapsed: typeof saved?.collapsed === 'boolean' ? saved.collapsed : defaults.collapsed,
      openedGroups: Array.isArray(saved?.openedGroups)
        ? ['basic', 'system'].filter(group => saved.openedGroups.includes(group))
        : defaults.openedGroups
    }
  } catch {
    return defaults
  }
}

const sidebarPreferences = readSidebarPreferences()
const auth = useAuthStore()
const tab = ref('kbs')
const menu = ref(null)
const openedGroups = ref(sidebarPreferences.openedGroups)
const isCollapsed = ref(sidebarPreferences.collapsed)
let togglingSidebar = true

function saveSidebarPreferences() {
  try {
    window.localStorage.setItem(sidebarStorageKey, JSON.stringify({
      collapsed: isCollapsed.value,
      openedGroups: openedGroups.value
    }))
  } catch {
    // 浏览器禁用或耗尽本地存储时，仍允许本次页面正常展开、折叠。
  }
}

function restoreGroups() {
  if (isCollapsed.value) return
  for (const index of auth.isAdmin ? ['basic', 'system'] : ['basic']) {
    menu.value[openedGroups.value.includes(index) ? 'open' : 'close'](index)
  }
}

onMounted(async () => {
  await nextTick()
  // 框架初始化会自动展开当前选中项的父菜单，随后恢复用户保存的分组状态。
  restoreGroups()
  togglingSidebar = false
})

function selectMenu(index) {
  tab.value = index
}

function rememberOpen(index) {
  if (!isCollapsed.value && !togglingSidebar && !openedGroups.value.includes(index)) {
    openedGroups.value.push(index)
    saveSidebarPreferences()
  }
}

function rememberClose(index) {
  if (!isCollapsed.value && !togglingSidebar) {
    openedGroups.value = openedGroups.value.filter(group => group !== index)
    saveSidebarPreferences()
  }
}

async function toggleSidebar() {
  if (togglingSidebar) return
  togglingSidebar = true
  isCollapsed.value = !isCollapsed.value
  await nextTick()
  restoreGroups()
  togglingSidebar = false
  saveSidebarPreferences()
}

function openCollapsedGroup(index) {
  if (isCollapsed.value) menu.value.open(index)
}

function closeGroup(index) {
  menu.value.close(index)
  rememberClose(index)
}

// 同时支持内联子菜单和侧栏收起后的浮层，跳过已隐藏的菜单项。
async function onMenuKeydown(event) {
  const item = event.target.closest('[role="menuitem"]')
  if (!item) return
  const isGroup = item.classList.contains('el-sub-menu')
  const index = item.dataset.menuIndex
  const isOpen = item.getAttribute('aria-expanded') === 'true'
  if (event.key === 'Enter' || event.key === ' ') {
    event.preventDefault()
    event.stopPropagation()
    if (isGroup) {
      if (isOpen) closeGroup(index)
      else menu.value.open(index)
    }
    else item.click()
    return
  }
  if (event.key === 'ArrowRight' && isGroup) {
    event.preventDefault()
    event.stopPropagation()
    menu.value.open(index)
    await nextTick()
    document.querySelector(`[data-menu-group="${index}"]`)?.focus()
    return
  }
  if (event.key === 'ArrowLeft' || event.key === 'Escape') {
    const group = isGroup ? index : item.dataset.menuGroup
    event.preventDefault()
    event.stopPropagation()
    closeGroup(group)
    document.querySelector(`.admin-menu [data-menu-index="${group}"]`)?.focus()
    return
  }
  if (!['ArrowUp', 'ArrowDown', 'Home', 'End'].includes(event.key)) return
  event.preventDefault()
  event.stopPropagation()
  const items = Array.from(document.querySelectorAll('.admin-menu [data-menu-index], .admin-submenu-popup [data-menu-index]'))
    .filter(element => element.getClientRects().length > 0 && (!element.dataset.menuGroup
      || document.querySelector(`.admin-menu [data-menu-index="${element.dataset.menuGroup}"]`)?.getAttribute('aria-expanded') === 'true'))
  const current = items.indexOf(item)
  const next = event.key === 'Home' ? 0 : event.key === 'End' ? items.length - 1
    : (current + (event.key === 'ArrowDown' ? 1 : -1) + items.length) % items.length
  items[next].focus()
}
</script>

<style scoped>
.admin-page { height: 100%; overflow: hidden; }
.admin-layout { height: 100%; min-height: 0; }
.admin-sidebar {
  display: flex;
  flex-direction: column;
  flex-shrink: 0;
  overflow: hidden;
  background: var(--el-bg-color);
  border-right: 1px solid var(--el-border-color-light);
  transition: width 0.2s ease;
}
.sidebar-header { position: relative; flex-shrink: 0; height: 80px; }
.sidebar-brand {
  display: flex;
  align-items: center;
  gap: 12px;
  width: fit-content;
  margin: 22px 0 0 20px;
  color: var(--el-text-color-primary);
  text-decoration: none;
}
.sidebar-brand-copy { display: flex; flex-direction: column; gap: 4px; white-space: nowrap; }
.sidebar-brand-copy strong { font-size: 18px; font-weight: 600; line-height: 22px; }
.sidebar-brand-copy > span { color: var(--el-text-color-secondary); font-size: 12px; line-height: 16px; }
.sidebar-toggle { position: absolute; top: 24px; right: 12px; width: 28px; height: 28px; padding: 0; color: var(--el-text-color-regular); }
.sidebar-toggle .el-icon { font-size: 18px; }
.sidebar-navigation { flex: 1; min-height: 0; overflow-x: hidden; overflow-y: auto; }
.admin-menu { width: 100%; border-right: 0; --el-menu-item-height: 48px; --el-menu-sub-item-height: 48px; }
.admin-menu :deep(.el-sub-menu__title) { height: 48px; margin: 0 12px 4px; padding: 0 12px; border-radius: var(--el-border-radius-base); font-weight: 600; }
.admin-menu :deep(.el-sub-menu__title > .el-icon:not(.el-sub-menu__icon-arrow)) { width: 20px; margin-right: 12px; color: var(--el-text-color-regular); font-size: 20px; }
.admin-menu :deep(.el-sub-menu__icon-arrow) { right: 12px; margin-right: 0; font-size: 14px; }
.admin-menu :deep(.el-sub-menu.is-active > .el-sub-menu__title) { color: var(--el-color-primary); }
.admin-menu :deep(.el-sub-menu.is-active > .el-sub-menu__title > .el-icon) { color: inherit; }
.admin-menu :deep(.system-menu-group) { margin-top: 12px; }
.admin-menu :deep(.el-menu-item) { height: 48px; min-width: 0; margin: 0 12px 4px; padding: 0 12px 0 44px !important; border-radius: var(--el-border-radius-base); font-weight: 500; }
.admin-menu :deep(.el-menu-item .el-icon) { width: 20px; margin-right: 12px; color: var(--el-text-color-regular); font-size: 20px; }
.admin-menu :deep(.el-menu-item:hover) { background: var(--el-fill-color-light); }
.admin-menu :deep(.el-menu-item.is-active) { color: var(--el-color-primary); background: var(--el-color-primary-light-9); }
.admin-menu :deep(.el-menu-item.is-active .el-icon) { color: inherit; }
.admin-menu :deep(.el-menu-item:focus-visible) { outline: 2px solid var(--el-color-primary); outline-offset: -2px; }
.admin-menu :deep(.el-sub-menu:focus-visible) { outline: none; }
.admin-menu :deep(.el-sub-menu:focus-visible > .el-sub-menu__title) { outline: 2px solid var(--el-color-primary); outline-offset: -2px; }
:global(.admin-submenu-popup .el-menu-item) { height: 48px; margin: 0 4px; border-radius: var(--el-border-radius-base); }
:global(.admin-submenu-popup .el-menu-item.is-active) { background: var(--el-color-primary-light-9); }
:global(.admin-submenu-popup .el-menu-item:focus-visible) { outline: 2px solid var(--el-color-primary); outline-offset: -2px; }
.sidebar-footer { flex-shrink: 0; padding: 12px; border-top: 1px solid var(--el-border-color-light); }
.sidebar-back { justify-content: flex-start; width: 100%; height: 44px; padding: 0 12px; }
.sidebar-back .el-icon { margin-right: 12px; font-size: 18px; }
.sidebar-brand:focus-visible, .sidebar-toggle:focus-visible, .sidebar-back:focus-visible { outline: 2px solid var(--el-color-primary); outline-offset: -2px; border-radius: var(--el-border-radius-base); }
.admin-sidebar--collapsed .sidebar-brand { margin: 12px auto 0; }
.admin-sidebar--collapsed .sidebar-toggle { top: 52px; right: 17px; }
.admin-sidebar--collapsed .admin-menu :deep(.el-sub-menu__title) { display: flex; justify-content: center; margin-right: 8px; margin-left: 8px; padding: 0; }
.admin-sidebar--collapsed .admin-menu :deep(.el-sub-menu__title > .el-icon) { margin-right: 0; }
.admin-sidebar--collapsed .sidebar-footer { padding: 12px 8px; }
.admin-sidebar--collapsed .sidebar-back { justify-content: center; padding: 0; }
.admin-sidebar--collapsed .sidebar-back .el-icon { margin-right: 0; }
.admin-content { min-width: 0; }
/* 仅高亮面板标题下的说明，保留弹窗和运行状态提示的原有配色。 */
.admin-content :deep(.panel-head + .tip.el-alert--info) {
  --el-alert-bg-color: var(--el-color-primary-light-9);
  --el-color-info: var(--el-text-color-primary);
  border: 1px solid var(--el-color-primary-light-7);
  border-inline-start: 4px solid var(--el-color-primary);
  line-height: 1.7;
}
.admin-content :deep(.panel-head + .tip.el-alert--info .el-alert__icon) {
  color: var(--el-color-primary-dark-2);
}
@media (prefers-reduced-motion: reduce) {
  .admin-sidebar { transition: none; }
}
</style>
