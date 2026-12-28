/// <reference types="vite/client" />

interface ImportMetaEnv {
  /** Base URL dell'API vista dal browser (predefinita `/api`), vedi `.env.example`. */
  readonly VITE_API_BASE_URL?: string;
  /** Base dei file della mappa (predefinita `<VITE_API_BASE_URL>/maps`), vedi `.env.example`. */
  readonly VITE_MAPS_BASE_URL?: string;
}

interface ImportMeta {
  readonly env: ImportMetaEnv;
}
