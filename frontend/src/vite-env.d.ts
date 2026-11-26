/// <reference types="vite/client" />

interface ImportMetaEnv {
  readonly VITE_API_BASE_URL?: string;
  readonly VITE_SENTRY_DSN_FRONTEND?: string;
}

interface ImportMeta {
  readonly env: ImportMetaEnv;
}
