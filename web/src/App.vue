<template>
  <router-view />
</template>

<style>
html, body, #app {
  height: 100%;
  margin: 0;
  font-family: "Helvetica Neue", Helvetica, "PingFang SC", "Microsoft YaHei", Arial, sans-serif;
  background: #f5f7fa;
}

/* MessageBox 的按钮由框架生成，复用同库图标装饰，不改确认、取消或审批行为。 */
.el-message-box__btns > .el-button:not(.is-loading)::before {
  content: '';
  display: inline-block;
  flex-shrink: 0;
  width: 1em;
  height: 1em;
  margin-right: 6px;
  background-color: currentColor;
  mask: url('./assets/icons/check.svg') center / contain no-repeat;
}
.el-message-box__btns > .el-button:first-of-type:not(:last-of-type):not(.is-loading)::before {
  mask-image: url('./assets/icons/close.svg');
}
</style>
