<template>
  <div class="login-wrap">
    <el-card class="login-card">
      <header class="login-brand">
        <img src="/smartkb.svg" width="48" height="48" alt="" />
        <div>
          <h2 class="title">SmartKB 企业知识库</h2>
          <p class="subtitle">智能问答 · 私有化部署</p>
        </div>
      </header>
      <el-form :model="form" @keyup.enter="submit">
        <el-form-item>
          <el-input v-model="form.username" placeholder="用户名" size="large">
            <template #prefix><el-icon><User /></el-icon></template>
          </el-input>
        </el-form-item>
        <el-form-item>
          <el-input v-model="form.password" type="password" placeholder="密码"
                    size="large" show-password>
            <template #prefix><el-icon><Lock /></el-icon></template>
          </el-input>
        </el-form-item>
        <el-button :icon="Right" type="primary" size="large" style="width:100%" :loading="loading"
                   @click="submit">登 录</el-button>
      </el-form>
    </el-card>
  </div>
</template>

<script setup>
import { reactive, ref } from 'vue'
import { useRouter } from 'vue-router'
import { ElMessage } from 'element-plus'
import { Lock, Right, User } from '@element-plus/icons-vue'
import { api } from '../api'
import { useAuthStore } from '../stores/auth'

const router = useRouter()
const auth = useAuthStore()
const form = reactive({ username: '', password: '' })
const loading = ref(false)

async function submit() {
  if (!form.username || !form.password) {
    ElMessage.warning('请输入用户名和密码')
    return
  }
  loading.value = true
  try {
    const resp = await api.login(form)
    auth.setLogin(resp)
    ElMessage.success(`欢迎，${resp.user.displayName}`)
    router.push('/chat')
  } catch (e) {
    ElMessage.error(e.message)
  } finally {
    loading.value = false
  }
}
</script>

<style scoped>
.login-wrap {
  height: 100%;
  display: flex;
  align-items: center;
  justify-content: center;
  background: linear-gradient(135deg, #1f3a5f 0%, #2c5f8a 100%);
}
.login-card { width: 380px; padding: 12px 8px; }
.login-brand { display: flex; align-items: center; justify-content: center; gap: 14px; margin: 8px 0 22px; }
.title { margin: 0; color: #1f3a5f; }
.subtitle { color: #999; margin: 4px 0 0; font-size: 13px; }
</style>
