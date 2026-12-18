import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import { defineConfig } from "vitest/config";
import react from "@vitejs/plugin-react";

const apiProxyTarget = process.env.VITE_API_PROXY_TARGET ?? "http://127.0.0.1:8080";

export default defineConfig({
  plugins: [react(), {
    name: "paylink-pages",
    configureServer(server) {
      server.middlewares.use((request, response, next) => {
        const path = request.url?.split("?")[0] ?? "/";
        if (!request.headers.accept?.includes("text/html") ||
            /^\/(api|health|assets)\//.test(path) || path === "/health" ||
            /^\/((index|pay|wallet|admin|agent|support)(\.html)?)?$/.test(path)) return next();
        response.writeHead(404, { "Content-Type": "text/html" });
        response.end(readFileSync(resolve(__dirname, "public/404.html")));
      });
    },
  }],
  build: {
    rollupOptions: {
      input: {
        index: resolve(__dirname, "index.html"),
        wallet: resolve(__dirname, "wallet.html"),
        pay: resolve(__dirname, "pay.html"),
        agent: resolve(__dirname, "agent.html"),
        support: resolve(__dirname, "support.html"),
        admin: resolve(__dirname, "admin.html"),
      },
    },
  },
  server: {
    proxy: {
      "/api": {
        target: apiProxyTarget,
        changeOrigin: true,
      },
      "/health": {
        target: apiProxyTarget,
        changeOrigin: true,
      },
    },
  },
  test: {
    globals: true,
    environment: "jsdom",
    setupFiles: ["./src/test/setup.ts"],
    include: ["src/__tests__/**/*.test.{ts,tsx}"],
  },
});
