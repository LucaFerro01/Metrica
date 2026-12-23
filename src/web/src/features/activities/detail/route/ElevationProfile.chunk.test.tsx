import { render, screen } from '@testing-library/react';
import { beforeAll, describe, expect, it, vi } from 'vitest';
import { i18n, initI18n } from '@/shared/i18n';
import { routeDetail } from '@/test/syntheticRoute';
import { RouteSection } from './RouteSection';

// Il chunk del grafico non si scarica (rete caduta, nuova versione pubblicata): l'importazione a richiesta fallisce.
vi.mock('./ElevationChart', () => {
  throw new Error('chunk non disponibile');
});

beforeAll(async () => {
  await initI18n();
  await i18n.changeLanguage('it');
});

describe('grafico non caricato', () => {
  it('mostra un avviso al suo posto; cursore e tabella restano usabili', async () => {
    vi.spyOn(console, 'error').mockImplementation(() => undefined);
    render(<RouteSection activity={routeDetail()} />);
    expect(await screen.findByRole('alert')).toHaveTextContent('Non è stato possibile caricare il grafico.');
    expect(screen.getByRole('button', { name: 'Ricarica la pagina' })).toBeInTheDocument();
    expect(screen.getByRole('slider', { name: 'Punto del percorso' })).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Mostra la tabella dei valori' })).toBeInTheDocument();
    expect(screen.queryByRole('img')).not.toBeInTheDocument();
  });
});
