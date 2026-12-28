import { Component, type ReactNode } from 'react';
import { useTranslation } from 'react-i18next';
import { Button } from '@/shared/ui';

/**
 * Confine locale per un pezzo caricato a richiesta: se il chunk non arriva, al suo posto compare `fallback` e il resto del
 * dettaglio resta intatto (quello di `app` non è importabile da una feature).
 */
export class ChunkBoundary extends Component<{ children: ReactNode; fallback: ReactNode }, { failed: boolean }> {
  state = { failed: false };
  static getDerivedStateFromError() {
    return { failed: true };
  }
  render() {
    return this.state.failed ? this.props.fallback : this.props.children;
  }
}

/** `React.lazy` conserva il rifiuto del primo caricamento: solo una pagina nuova riprova a scaricare il chunk. */
export function ChunkLoadError({ message }: { message: string }) {
  const { t } = useTranslation();
  return (
    <div role="alert" className="flex flex-wrap items-center gap-3 text-muted">
      <p>{message}</p>
      <Button variant="secondary" onClick={() => window.location.reload()}>
        {t('activities.detail.route.reload')}
      </Button>
    </div>
  );
}
