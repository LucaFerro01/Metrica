import '@testing-library/jest-dom/vitest';
import { cleanup, configure } from '@testing-library/react';
import { afterEach, beforeEach, vi } from 'vitest';

// jsdom non ha WebGL: in tutti i test il motore della mappa è quello finto (`maplibreEngine.test.ts` lo disattiva).
vi.mock('@/features/activities/detail/route/maplibreEngine', async () => (await import('@/features/activities/detail/route/fakeMapEngine')).fakeMapEngineModule);

// La prima apertura di una pagina con sezioni caricate in lazy compila a freddo i moduli (grafici compresi): il secondo
// predefinito di `findBy*`/`waitFor` non basta quando il file gira con gli altri in parallelo. Si aspetta di piu', senza
// rallentare i test che passano: l'attesa termina appena l'elemento compare.
configure({ asyncUtilTimeout: 5_000 });

// jsdom non implementa `scrollTo` e TanStack Router lo chiama a ogni navigazione (ripristino dello scorrimento):
// senza questo finto stampa "Not implemented" a ogni test.
beforeEach(() => {
  vi.stubGlobal('scrollTo', () => undefined);
});

// Senza `globals` Testing Library non registra da sola la pulizia del DOM tra un test e l'altro.
afterEach(() => {
  cleanup();
});
