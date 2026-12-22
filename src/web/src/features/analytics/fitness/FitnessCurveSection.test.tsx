import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeAll, describe, expect, it } from 'vitest';
import { i18n, initI18n } from '@/shared/i18n';
import { addDaysIso, json, loadResponse, queryOf, stubAnalyticsApi, todayUtc } from '@/test/fakeAnalyticsApi';
import { resetPersistedPreferences } from '@/test/resetPreferences';
import { FitnessCurveSection } from '..';

// Curva CTL/ATL/TSB per un intervallo scelto dal chiamante (DEC-022): stessa query e stesso grafico di «Curva di forma», ma senza
// selettore di intervallo e senza titolo di sezione (li fornisce la pagina che la ospita, ad esempio la Dashboard).

beforeAll(async () => {
  await initI18n();
  await i18n.changeLanguage('it');
});
afterEach(() => resetPersistedPreferences());

const today = todayUtc();
const interval = { from: addDaysIso(today, -2), to: today };

function wrap(range: { from: string; to: string }, queryClient: QueryClient) {
  return (
    <QueryClientProvider client={queryClient}>
      <FitnessCurveSection interval={range} />
    </QueryClientProvider>
  );
}

function mount(range = interval) {
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const view = render(wrap(range, queryClient));
  return { ...view, queryClient };
}

function curve(range: { from: string; to: string }) {
  return loadResponse(range, {
    seriesStart: range.from,
    days: [
      { day: range.from, load: 100, ctl: 2.4, atl: 14.3, tsb: 0 },
      { day: addDaysIso(range.from, 1), load: 0, ctl: 2.3, atl: 12.2, tsb: -11.9 },
      { day: range.to, load: 60, ctl: 12.34, atl: 30.56, tsb: -9.9 },
    ],
  });
}

const handlers = { 'GET /load': (call: Parameters<typeof queryOf>[0]) => json(curve({ from: queryOf(call).from!, to: queryOf(call).to! })) };

describe('FitnessCurveSection', () => {
  it('chiede /load con l\'intervallo passato come prop (date UTC) e mostra sintesi, grafico e tabella', async () => {
    const api = stubAnalyticsApi({ handlers });
    mount();
    expect(await screen.findByRole('img', { name: /^Curva di forma dal/ })).toBeInTheDocument();
    expect(api.to('GET /load')).toHaveLength(1);
    expect(queryOf(api.to('GET /load')[0]!)).toEqual(interval);
    expect(screen.getByText(/forma \(CTL\) 12,3/)).toBeInTheDocument();
    await userEvent.setup().click(screen.getByRole('button', { name: 'Mostra la tabella dei valori' }));
    const table = screen.getByRole('table', { name: 'Valori della curva di forma' });
    expect(within(table).getAllByRole('row')).toHaveLength(4);
  });

  it('non ha selettore di intervallo né titolo di sezione', async () => {
    stubAnalyticsApi({ handlers });
    mount();
    await screen.findByRole('img', { name: /^Curva di forma dal/ });
    expect(screen.queryByRole('group')).not.toBeInTheDocument();
    expect(screen.queryByRole('heading', { level: 2 })).not.toBeInTheDocument();
    expect(screen.queryByLabelText('Dal')).not.toBeInTheDocument();
  });

  it('cambiando la prop si rilegge con il nuovo intervallo', async () => {
    const api = stubAnalyticsApi({ handlers });
    const { rerender, queryClient } = mount();
    await screen.findByRole('img', { name: /^Curva di forma dal/ });
    const next = { from: addDaysIso(today, -9), to: addDaysIso(today, -3) };
    rerender(wrap(next, queryClient));
    await screen.findByText(/forma \(CTL\) 12,3/);
    await new Promise((resolve) => setTimeout(resolve, 0));
    expect(api.to('GET /load').map((call) => queryOf(call).from)).toEqual([interval.from, next.from]);
  });

  it('con un errore del servizio mostra l\'errore con «Riprova»', async () => {
    stubAnalyticsApi({ handlers: { 'GET /load': () => new Response(null, { status: 500 }) } });
    mount();
    expect(await screen.findByRole('alert')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Riprova' })).toBeInTheDocument();
  });
});
