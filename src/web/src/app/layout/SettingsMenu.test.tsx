import { screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { i18n } from '@/shared/i18n';
import { jsonResponse, listBody, stubActivitiesApi } from '@/test/fakeActivitiesApi';
import { installFakeMatchMedia } from '@/test/matchMedia';
import { renderApp } from '@/test/renderApp';
import { resetPersistedPreferences } from '@/test/resetPreferences';

let disposeTheme: (() => void) | undefined;

async function mount() {
  const result = await renderApp('/activities');
  disposeTheme = result.disposeTheme;
  return userEvent.setup();
}

const gear = () => screen.findByRole('button', { name: 'Impostazioni' });

beforeEach(() => {
  stubActivitiesApi(() => jsonResponse(listBody([])));
  resetPersistedPreferences();
  document.documentElement.classList.remove('dark');
  installFakeMatchMedia(false);
});

afterEach(async () => {
  disposeTheme?.();
  disposeTheme = undefined;
  vi.unstubAllGlobals();
  await i18n.changeLanguage('it');
});

describe('intestazione a riga unica', () => {
  it('ha titolo, utente, «Esci» e ingranaggio nella stessa intestazione, senza tema e lingua a vista', async () => {
    await mount();
    const banner = await screen.findByRole('banner');
    expect(within(banner).getByText('Metrica')).toBeInTheDocument();
    expect(within(banner).getByText('Anna Rossi')).toBeInTheDocument();
    expect(within(banner).getByRole('button', { name: 'Esci' })).toBeInTheDocument();
    expect(within(banner).getByRole('button', { name: 'Impostazioni' })).toBeInTheDocument();
    expect(screen.queryByRole('group', { name: 'Tema' })).not.toBeInTheDocument();
    expect(screen.queryByRole('group', { name: 'Lingua' })).not.toBeInTheDocument();
  });
});

describe('pannello delle impostazioni', () => {
  it('l\'ingranaggio espone nome, aria-haspopup, aria-expanded e aria-controls', async () => {
    const user = await mount();
    const button = await gear();
    expect(button).toHaveAttribute('aria-haspopup', 'dialog');
    expect(button).toHaveAttribute('aria-expanded', 'false');
    await user.click(button);
    const dialog = await screen.findByRole('dialog', { name: 'Impostazioni' });
    expect(button).toHaveAttribute('aria-expanded', 'true');
    expect(button.getAttribute('aria-controls')).toBe(dialog.id);
    expect(dialog).toHaveAttribute('aria-modal', 'true');
  });

  it('contiene tema e lingua, e sposta il focus dentro', async () => {
    const user = await mount();
    await user.click(await gear());
    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).getByRole('group', { name: 'Tema' })).toBeInTheDocument();
    expect(within(dialog).getByRole('group', { name: 'Lingua' })).toBeInTheDocument();
    expect(dialog.contains(document.activeElement)).toBe(true);
  });

  it('si chiude con Esc e riporta il focus sull\'ingranaggio', async () => {
    const user = await mount();
    const button = await gear();
    await user.click(button);
    await screen.findByRole('dialog');
    await user.keyboard('{Escape}');
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
    expect(button).toHaveAttribute('aria-expanded', 'false');
    expect(button).toHaveFocus();
  });

  it('si chiude con un clic fuori, ma non con un clic dentro', async () => {
    const user = await mount();
    await user.click(await gear());
    const dialog = await screen.findByRole('dialog');
    await user.click(within(dialog).getByText('Impostazioni'));
    expect(screen.getByRole('dialog')).toBeInTheDocument();
    await user.click(screen.getByRole('main'));
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
  });

  it('un secondo clic sull\'ingranaggio chiude', async () => {
    const user = await mount();
    const button = await gear();
    await user.click(button);
    await screen.findByRole('dialog');
    await user.click(button);
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
  });

  it('il focus non esce con Tab e Maiusc+Tab', async () => {
    const user = await mount();
    await user.click(await gear());
    const dialog = await screen.findByRole('dialog');
    const controls = within(dialog).getAllByRole('button');
    expect(controls).toHaveLength(5);
    controls[0]?.focus();
    await user.tab({ shift: true });
    expect(controls[4]).toHaveFocus();
    await user.tab();
    expect(controls[0]).toHaveFocus();
    for (let i = 0; i < 12; i += 1) {
      await user.tab();
      expect(dialog.contains(document.activeElement)).toBe(true);
    }
  });

  it('con il movimento ridotto si chiude subito, senza attendere la transizione', async () => {
    const user = await mount();
    vi.stubGlobal('matchMedia', (query: string) => ({
      matches: query.includes('prefers-reduced-motion'),
      media: query,
      addEventListener: () => undefined,
      removeEventListener: () => undefined,
    }));
    await user.click(await gear());
    const dialog = await screen.findByRole('dialog');
    expect(dialog.className).toContain('motion-reduce:transition-none');
    await user.keyboard('{Escape}');
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
  });

  it('senza movimento ridotto il pannello resta montato (inerte) durante la chiusura', async () => {
    const user = await mount();
    await user.click(await gear());
    const dialog = await screen.findByRole('dialog');
    await user.keyboard('{Escape}');
    expect(dialog).toBeInTheDocument();
    expect(dialog).toHaveAttribute('inert');
    await waitFor(() => expect(dialog).not.toBeInTheDocument());
  });

  it('cambiare tema e lingua dal pannello funziona e il pannello resta aperto', async () => {
    const user = await mount();
    await user.click(await gear());
    const dialog = await screen.findByRole('dialog');
    await user.click(within(dialog).getByRole('button', { name: 'Scuro' }));
    expect(document.documentElement).toHaveClass('dark');
    await user.click(within(dialog).getByRole('button', { name: 'English' }));
    expect(await screen.findByRole('button', { name: 'Settings' })).toBeInTheDocument();
    expect(screen.getByRole('dialog', { name: 'Settings' })).toBeInTheDocument();
  });
});
