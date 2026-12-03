# ---------- 构建阶段 ----------
FROM node:22-alpine AS build
COPY --from=ghcr.io/pnpm/pnpm:12.23.0-alpine /opt/pnpm /opt/pnpm
RUN ln -s /opt/pnpm/pnpm /usr/local/bin/pnpm
WORKDIR /app

COPY package.json pnpm-lock.yaml pnpm-workspace.yaml ./
COPY scripts/check-package-manager.mjs ./scripts/check-package-manager.mjs
RUN pnpm install --frozen-lockfile --registry=https://registry.npmmirror.com

COPY . .
RUN pnpm run build

# ---------- 运行阶段：Nginx 托管静态文件并反代 API ----------
FROM nginx:alpine AS final
COPY --from=build /app/dist /usr/share/nginx/html
COPY nginx.conf /etc/nginx/conf.d/default.conf
EXPOSE 80
