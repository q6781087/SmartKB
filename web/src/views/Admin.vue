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
            <el-icon class="sidebar-brand-icon"><Reading /></el-icon>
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
              @click="isCollapsed = !isCollapsed"
            >
              <el-icon><DArrowRight v-if="isCollapsed" /><DArrowLeft v-else /></el-icon>
            </el-button>
          </el-tooltip>
        </header>

        <nav id="admin-navigation" class="sidebar-navigation" aria-label="管理后台导航">
          <el-menu
            :default-active="tab"
            :collapse="isCollapsed"
            :collapse-transition="false"
            class="admin-menu"
            @select="selectMenu"
            @keydown.capture="onMenuKeydown"
          >
            <el-menu-item-group>
              <template #title><span v-if="!isCollapsed">基础管理</span></template>
              <el-menu-item index="users" data-menu-index="users" aria-label="用户管理" :tabindex="focusedMenu === 'users' ? 0 : -1">
                <el-icon><User /></el-icon>
                <template #title>用户管理</template>
              </el-menu-item>
              <el-menu-item index="roles" data-menu-index="roles" aria-label="角色管理" :tabindex="focusedMenu === 'roles' ? 0 : -1">
                <el-icon><Key /></el-icon>
                <template #title>角色管理</template>
              </el-menu-item>
              <el-menu-item index="kbs" data-menu-index="kbs" aria-label="知识库管理" :tabindex="focusedMenu === 'kbs' ? 0 : -1">
                <el-icon><Reading /></el-icon>
                <template #title>知识库管理</template>
              </el-menu-item>
            </el-menu-item-group>
            <el-menu-item-group v-if="auth.isAdmin" class="system-menu-group">
              <template #title><span v-if="!isCollapsed">系统管理</span></template>
              <el-menu-item index="tools" data-menu-index="tools" aria-label="工具注册表" :tabindex="focusedMenu === 'tools' ? 0 : -1">
                <el-icon><Share /></el-icon>
                <template #title>工具注册表</template>
              </el-menu-item>
              <el-menu-item index="usage" data-menu-index="usage" aria-label="AI 观测" :tabindex="focusedMenu === 'usage' ? 0 : -1">
                <el-icon><Histogram /></el-icon>
                <template #title>AI 观测</template>
              </el-menu-item>
              <el-menu-item index="settings" data-menu-index="settings" aria-label="RAG 配置" :tabindex="focusedMenu === 'settings' ? 0 : -1">
                <el-icon><Setting /></el-icon>
                <template #title>RAG 配置</template>
              </el-menu-item>
              <el-menu-item index="audit" data-menu-index="audit" aria-label="审计日志" :tabindex="focusedMenu === 'audit' ? 0 : -1">
                <el-icon><Document /></el-icon>
                <template #title>审计日志</template>
              </el-menu-item>
            </el-menu-item-group>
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
        <KbPanel v-else />
      </el-main>
    </el-container>
  </div>
</template>

<script setup>
import { ref } from 'vue'
import { Back, DArrowLeft, DArrowRight, Document, Histogram, Key, Reading, Setting, Share, User } from '@element-plus/icons-vue'
import { useAuthStore } from '../stores/auth'
import UsersPanel from '../components/UsersPanel.vue'
import RolesPanel from '../components/RolesPanel.vue'
import KbPanel from '../components/KbPanel.vue'
import ToolsPanel from '../components/ToolsPanel.vue'
import UsagePanel from '../components/UsagePanel.vue'
import SettingsPanel from '../components/SettingsPanel.vue'
import AuditPanel from '../components/AuditPanel.vue'

const auth = useAuthStore()
const tab = ref('kbs')
const focusedMenu = ref('kbs')
const isCollapsed = ref(window.matchMedia('(max-width: 768px)').matches)

function selectMenu(index) {
  tab.value = index
  focusedMenu.value = index
}

// Element Plus 的垂直分组菜单补充键盘操作，展开与折叠时使用同一组可见菜单。
function onMenuKeydown(event) {
  const item = event.target.closest('[role="menuitem"]')
  if (!item) return
  if (event.key === 'Enter' || event.key === ' ') {
    event.preventDefault()
    event.stopPropagation()
    item.click()
    return
  }
  if (!['ArrowUp', 'ArrowDown', 'Home', 'End'].includes(event.key)) return
  event.preventDefault()
  event.stopPropagation()
  const items = Array.from(event.currentTarget.querySelectorAll('[role="menuitem"]'))
  const current = items.indexOf(item)
  const next = event.key === 'Home' ? 0 : event.key === 'End' ? items.length - 1
    : (current + (event.key === 'ArrowDown' ? 1 : -1) + items.length) % items.length
  focusedMenu.value = items[next].dataset.menuIndex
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
.admin-menu { width: 100%; border-right: 0; --el-menu-item-height: 48px; }
.admin-menu :deep(.el-menu-item-group__title) {
  box-sizing: border-box;
  height: 36px;
  padding: 8px 24px 12px;
  color: var(--el-text-color-secondary);
  font-size: 12px;
  line-height: 16px;
}
.admin-menu :deep(.system-menu-group) { margin-top: 12px; }
.admin-menu :deep(.el-menu-item) { height: 48px; margin: 0 12px 4px; padding: 0 12px !important; border-radius: var(--el-border-radius-base); font-weight: 500; }
.admin-menu :deep(.el-menu-item .el-icon) { width: 20px; margin-right: 12px; color: var(--el-text-color-regular); font-size: 20px; }
.admin-menu :deep(.el-menu-item:hover) { background: var(--el-fill-color-light); }
.admin-menu :deep(.el-menu-item.is-active) { color: var(--el-color-primary); background: var(--el-color-primary-light-9); }
.admin-menu :deep(.el-menu-item.is-active .el-icon) { color: inherit; }
.admin-menu :deep(.el-menu-item:focus-visible) { outline: 2px solid var(--el-color-primary); outline-offset: -2px; }
.sidebar-footer { flex-shrink: 0; padding: 12px; border-top: 1px solid var(--el-border-color-light); }
.sidebar-back { justify-content: flex-start; width: 100%; height: 44px; padding: 0 12px; }
.sidebar-back .el-icon { margin-right: 12px; font-size: 18px; }
.sidebar-brand:focus-visible, .sidebar-toggle:focus-visible, .sidebar-back:focus-visible { outline: 2px solid var(--el-color-primary); outline-offset: -2px; border-radius: var(--el-border-radius-base); }
.admin-sidebar--collapsed .sidebar-brand { margin: 14px 0 0 19px; }
.admin-sidebar--collapsed .sidebar-toggle { top: 52px; right: 17px; }
.admin-sidebar--collapsed .admin-menu :deep(.el-menu-item) { margin-right: 8px; margin-left: 8px; padding: 0 !important; }
.admin-sidebar--collapsed .admin-menu :deep(.el-menu-item .el-icon) { margin-right: 0; }
.admin-sidebar--collapsed .admin-menu :deep(.el-menu-tooltip__trigger) { justify-content: center; padding: 0; }
.admin-sidebar--collapsed .admin-menu :deep(.el-menu-item-group:first-child > .el-menu-item-group__title) { height: 28px; margin: 8px 12px 0; padding: 0; border-top: 1px solid var(--el-border-color-light); }
.admin-sidebar--collapsed .admin-menu :deep(.system-menu-group > .el-menu-item-group__title) { margin: 0 12px; padding: 0; border-top: 1px solid var(--el-border-color-light); }
.admin-sidebar--collapsed .sidebar-footer { padding: 12px 8px; }
.admin-sidebar--collapsed .sidebar-back { justify-content: center; padding: 0; }
.admin-sidebar--collapsed .sidebar-back .el-icon { margin-right: 0; }
.admin-content { min-width: 0; }
@media (prefers-reduced-motion: reduce) {
  .admin-sidebar { transition: none; }
}
</style>
