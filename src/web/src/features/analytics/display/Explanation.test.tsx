import { render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { beforeEach, describe, expect, it } from 'vitest';
import { i18n, initI18n } from '@/shared/i18n';
import { resetPersistedPreferences } from '@/test/resetPreferences';
import { Explanation } from './Explanation';

// Spiegazione di un numero (REQ-027): metodo, dati usati, limiti e versione, costruiti SOLO dai codici dell'API tramite le
// chiavi di traduzione. Un codice sconosciuto dà un testo generico: mai il codice grezzo né testo del server.

beforeEach(async () => {
  resetPersistedPreferences();
  await initI18n();
  await i18n.changeLanguage('it');
});

describe('Explanation', () => {
  it('è un pulsante con aria-expanded che apre e chiude il pannello, da tastiera', async () => {
    const user = userEvent.setup();
    render(<Explanation subject="FTP stimata" method="ftp-95pct-20min" algorithmVersion={1} />);
    const button = screen.getByRole('button', { name: 'Come si calcola: FTP stimata' });
    expect(button).toHaveAttribute('aria-expanded', 'false');
    expect(button.className).toContain('min-h-11');
    expect(screen.queryByRole('region', { name: 'Spiegazione: FTP stimata' })).not.toBeInTheDocument();

    button.focus();
    await user.keyboard('{Enter}');
    expect(button).toHaveAttribute('aria-expanded', 'true');
    const panel = screen.getByRole('region', { name: 'Spiegazione: FTP stimata' });
    expect(button).toHaveAttribute('aria-controls', panel.id);

    await user.keyboard(' ');
    expect(button).toHaveAttribute('aria-expanded', 'false');
    expect(screen.queryByRole('region', { name: 'Spiegazione: FTP stimata' })).not.toBeInTheDocument();
  });

  it('Esc chiude il pannello e riporta il focus sul pulsante', async () => {
    const user = userEvent.setup();
    render(<Explanation subject="FTP stimata" method="ftp-95pct-20min" algorithmVersion={1} />);
    const button = screen.getByRole('button', { name: 'Come si calcola: FTP stimata' });
    await user.click(button);
    await user.keyboard('{Escape}');
    expect(button).toHaveAttribute('aria-expanded', 'false');
    expect(button).toHaveFocus();
  });

  it('mostra metodo, fonte, dati usati, limiti e versione dell\'algoritmo dai codici', async () => {
    const user = userEvent.setup();
    render(
      <Explanation
        subject="FTP stimata"
        method="ftp-95pct-20min"
        dataUsed={['window=20min', 'window-days=90', 'efforts=4', 'near-best=3', 'best-age-days=12']}
        limits={['indicative', '20min-may-not-be-maximal', 'no-lab-test']}
        algorithmVersion={3}
      />,
    );
    await user.click(screen.getByRole('button', { name: 'Come si calcola: FTP stimata' }));
    const panel = screen.getByRole('region', { name: 'Spiegazione: FTP stimata' });
    expect(within(panel).getByText(/95% della migliore potenza media su 20 minuti/)).toBeInTheDocument();
    expect(within(panel).getByText(/Allen e Coggan/)).toBeInTheDocument();
    expect(within(panel).getByText('Finestra dello sforzo: 20 minuti')).toBeInTheDocument();
    expect(within(panel).getByText('Finestra considerata: 90 giorni')).toBeInTheDocument();
    expect(within(panel).getByText('Sforzi di 20 minuti considerati: 4')).toBeInTheDocument();
    expect(within(panel).getByText('Sforzi vicini al migliore (entro il 90%): 3')).toBeInTheDocument();
    expect(within(panel).getByText('Età del miglior sforzo: 12 giorni')).toBeInTheDocument();
    expect(within(panel).getByText(/Non è un consiglio medico né un test di laboratorio/)).toBeInTheDocument();
    expect(within(panel).getByText(/Un 20 minuti da allenamento può non essere massimale/)).toBeInTheDocument();
    expect(within(panel).getByText('Versione dell\'algoritmo: 3')).toBeInTheDocument();
  });

  it('dichiara i parametri usati (costanti, partenza della serie) e li formatta nella lingua', async () => {
    const user = userEvent.setup();
    render(
      <Explanation
        subject="CTL, ATL e TSB"
        method="ctl-atl-ema-1-over-n"
        parameters={[
          { code: 'ctl-days', value: 42 },
          { code: 'atl-days', value: 7 },
          { code: 'series-start', value: '2026-03-02' },
        ]}
        algorithmVersion={1}
      />,
    );
    await user.click(screen.getByRole('button', { name: 'Come si calcola: CTL, ATL e TSB' }));
    const panel = screen.getByRole('region', { name: 'Spiegazione: CTL, ATL e TSB' });
    expect(within(panel).getByText('Costante CTL: 42 giorni')).toBeInTheDocument();
    expect(within(panel).getByText('Costante ATL: 7 giorni')).toBeInTheDocument();
    expect(within(panel).getByText('Le medie partono dal 2 mar 2026')).toBeInTheDocument();
  });

  it('codici sconosciuti (metodo, dati, limiti, parametri): testo generico, mai il codice né testo libero', async () => {
    const user = userEvent.setup();
    render(
      <Explanation
        subject="Qualcosa"
        method="metodo-inventato-dal-server"
        dataUsed={['chiave-nuova=segreto-del-server', 'stream:sensore-nuovo', 'window-days=<script>']}
        limits={['limite-nuovo']}
        parameters={[{ code: 'ctl-days', value: Number.NaN }]}
        algorithmVersion={1}
      />,
    );
    await user.click(screen.getByRole('button', { name: 'Come si calcola: Qualcosa' }));
    const panel = screen.getByRole('region', { name: 'Spiegazione: Qualcosa' });
    expect(within(panel).getByText(/Metodo di calcolo non riconosciuto/)).toBeInTheDocument();
    expect(within(panel).getAllByText('Altro dato usato, non descritto').length).toBeGreaterThanOrEqual(2);
    expect(within(panel).getByText('Altro limite, non descritto')).toBeInTheDocument();
    for (const raw of ['metodo-inventato', 'segreto-del-server', 'sensore-nuovo', 'limite-nuovo', '<script>', 'chiave-nuova']) {
      expect(panel).not.toHaveTextContent(raw);
    }
    expect(within(panel).queryByText(/Costante CTL/)).not.toBeInTheDocument();
  });

  it('in inglese i testi vengono dalle traduzioni inglesi', async () => {
    const user = userEvent.setup();
    await i18n.changeLanguage('en');
    render(<Explanation subject="Estimated FTP" method="ftp-95pct-20min" limits={['no-lab-test']} dataUsed={['efforts=4']} algorithmVersion={1} />);
    await user.click(screen.getByRole('button', { name: 'How it is calculated: Estimated FTP' }));
    const panel = screen.getByRole('region', { name: 'Explanation: Estimated FTP' });
    expect(within(panel).getByText('20-minute efforts considered: 4')).toBeInTheDocument();
    expect(within(panel).getByText('Algorithm version: 1')).toBeInTheDocument();
  });
});
