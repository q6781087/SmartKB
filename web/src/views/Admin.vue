<template>
  <div class="admin-page">
    <el-container>
      <el-aside width="200px" class="menu">
        <div class="menu-brand" @click="$router.push('/chat')">← SmartKB</div>
        <el-menu :default-active="tab" @select="(t) => (tab = t)">
          <el-menu-item index="users">用户管理</el-menu-item>
          <el-menu-item index="roles">角色管理</el-menu-item>
          <el-menu-item index="kbs">知识库管理</el-menu-item>
          <el-menu-item v-if="auth.isAdmin" index="tools">工具注册表</el-menu-item>
          <el-menu-item v-if="auth.isAdmin" index="usage">AI 观测</el-menu-item>
          <el-menu-item v-if="auth.isAdmin" index="settings">RAG 配置</el-menu-item>
          <el-menu-item v-if="auth.isAdmin" index="audit">审计日志</el-menu-item>
          <el-menu-item v-if="auth.isAdmin" index="approvals">工具审批记录</el-menu-item>
          <el-menu-item v-if="auth.isAdmin" index="eval">检索评测</el-menu-item>
        </el-menu>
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
import { Back, DArrowLeft, DArrowRight, Document, Grid, Histogram, Key, Operation, Reading, Setting, Share, User } from '@element-plus/icons-vue'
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
.sidebar-brand-icon { flex-shrink: 0; color: var(--el-color-primary); font-size: 26px; }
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
.admin-sidebar--collapsed .sidebar-brand { margin: 14px 0 0 19px; }
.admin-sidebar--collapsed .sidebar-toggle { top: 52px; right: 17px; }
.admin-sidebar--collapsed .admin-menu :deep(.el-sub-menu__title) { display: flex; justify-content: center; margin-right: 8px; margin-left: 8px; padding: 0; }
.admin-sidebar--collapsed .admin-menu :deep(.el-sub-menu__title > .el-icon) { margin-right: 0; }
.admin-sidebar--collapsed .sidebar-footer { padding: 12px 8px; }
.admin-sidebar--collapsed .sidebar-back { justify-content: center; padding: 0; }
.admin-sidebar--collapsed .sidebar-back .el-icon { margin-right: 0; }
.admin-content { min-width: 0; }
@media (prefers-reduced-motion: reduce) {
  .admin-sidebar { transition: none; }
}
</style>
