import { render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { lazy } from 'react';
import { beforeAll, describe, expect, it } from 'vitest';
import { i18n, initI18n } from '@/shared/i18n';
import en from '@/shared/i18n/locales/en.json';
import it_ from '@/shared/i18n/locales/it.json';
import { ChartFigure, LoadingStatus, TableDisclosure } from '.';

// Componenti condivisi (DEC-022): figura accessibile di un grafico, tabella alternativa a comparsa e stato di caricamento. Si usano
// da più feature, quindi vivono in `shared/ui` e i loro testi nel namespace condiviso `common.chart`.

beforeAll(async () => {
  await initI18n();
  await i18n.changeLanguage('it');
});

describe('LoadingStatus', () => {
  it('è una regione di stato annunciata con cortesia e mostra il testo', () => {
    render(<LoadingStatus label="Caricamento in corso…" />);
    const status = screen.getByRole('status');
    expect(status).toHaveAttribute('aria-live', 'polite');
    expect(status).toHaveTextContent('Caricamento in corso…');
  });

  it('l\'icona che gira si ferma se si riduce il movimento', () => {
    const { container } = render(<LoadingStatus label="x" />);
    expect(container.querySelector('svg')).toHaveClass('animate-spin', 'motion-reduce:animate-none');
    expect(container.querySelector('svg')).toHaveAttribute('aria-hidden', 'true');
  });
});

describe('ChartFigure', () => {
  const legend = [
    { label: 'Forma', color: 'var(--chart-1)' },
    { label: 'Fatica', color: 'var(--chart-2)', dash: '8 4' },
  ] as const;

  it('espone il grafico come immagine con nome e descrizione, e la legenda di testo', () => {
    render(
      <ChartFigure label="Curva dal 1 al 7" description="I valori sono anche nella tabella." legend={legend}>
        <p>grafico</p>
      </ChartFigure>,
    );
    const image = screen.getByRole('img', { name: 'Curva dal 1 al 7' });
    expect(image).toHaveAccessibleDescription('I valori sono anche nella tabella.');
    expect(within(image).getByText('grafico')).toBeInTheDocument();
    const list = screen.getByRole('list', { name: 'Legenda' });
    expect(within(list).getAllByRole('listitem').map((li) => li.textContent)).toEqual(['Forma', 'Fatica']);
  });

  it('senza legenda non mostra la lista', () => {
    render(
      <ChartFigure label="Grafico" description="d">
        <p>g</p>
      </ChartFigure>,
    );
    expect(screen.queryByRole('list')).not.toBeInTheDocument();
  });

  it('mentre il grafico (caricato a richiesta) arriva mostra il messaggio di caricamento tradotto', async () => {
    let release!: () => void;
    const Lazy = lazy(() => new Promise<{ default: () => React.ReactElement }>((resolve) => (release = () => resolve({ default: () => <p>pronto</p> }))));
    render(
      <ChartFigure label="Grafico" description="d">
        <Lazy />
      </ChartFigure>,
    );
    expect(screen.getByRole('status')).toHaveTextContent('Caricamento del grafico…');
    release();
    expect(await screen.findByText('pronto')).toBeInTheDocument();
    expect(screen.queryByRole('status')).not.toBeInTheDocument();
  });

  it('in inglese la legenda e il caricamento cambiano lingua', async () => {
    await i18n.changeLanguage('en');
    try {
      render(
        <ChartFigure label="Chart" description="d" legend={legend}>
          <p>g</p>
        </ChartFigure>,
      );
      expect(screen.getByRole('list', { name: 'Legend' })).toBeInTheDocument();
    } finally {
      await i18n.changeLanguage('it');
    }
  });
});

describe('TableDisclosure', () => {
  it('la tabella non è nel DOM finché non si apre; il pulsante ha aria-expanded e cambia nome', async () => {
    const user = userEvent.setup();
    render(
      <TableDisclosure>
        <table aria-label="Valori">
          <tbody>
            <tr>
              <td>1</td>
            </tr>
          </tbody>
        </table>
      </TableDisclosure>,
    );
    const button = screen.getByRole('button', { name: 'Mostra la tabella dei valori' });
    expect(button).toHaveAttribute('aria-expanded', 'false');
    expect(button).not.toHaveAttribute('aria-controls');
    expect(screen.queryByRole('table')).not.toBeInTheDocument();

    await user.click(button);
    const open = screen.getByRole('button', { name: 'Nascondi la tabella dei valori' });
    expect(open).toHaveAttribute('aria-expanded', 'true');
    expect(screen.getByRole('table', { name: 'Valori' }).closest('div')).toHaveAttribute('id', open.getAttribute('aria-controls'));

    await user.click(open);
    expect(screen.queryByRole('table')).not.toBeInTheDocument();
  });

  it('si apre da tastiera', async () => {
    const user = userEvent.setup();
    render(
      <TableDisclosure>
        <p>contenuto</p>
      </TableDisclosure>,
    );
    await user.tab();
    await user.keyboard('{Enter}');
    expect(screen.getByText('contenuto')).toBeInTheDocument();
  });
});

describe('chiavi condivise', () => {
  type Tree = { [key: string]: string | Tree };
  const chartKeys = ['loading', 'showTable', 'hideTable', 'legend', 'tableHint', 'day'];

  it('i testi dei grafici stanno in common.chart in entrambe le lingue e non più in analytics.chart', () => {
    for (const locale of [it_, en] as unknown as Tree[]) {
      expect(Object.keys((locale.common as Tree).chart as Tree).sort()).toEqual([...chartKeys].sort());
      expect((locale.analytics as Tree).chart).toBeUndefined();
    }
  });
});
