import { describe, expect, it } from 'vitest';
import en from '@/shared/i18n/locales/en.json';
import it_ from '@/shared/i18n/locales/it.json';

// Controllo trasversale (REQ-038): ogni chiave di traduzione che i sorgenti della feature usano esiste in italiano E in inglese, così
// nessuna pagina mostra una chiave nuda o un testo mancante in una lingua. Le chiavi si ricavano dai sorgenti (non test) con due regole:
// una stringa letterale che comincia con un namespace delle traduzioni è una chiave; in un modello `a.b.${x}` conta il prefisso fisso,
// che deve avere almeno una foglia (le chiavi dinamiche sono famiglie: sport, stati, codici di errore). Limite dichiarato: una chiave composta da
// una costante (`${BASE}.x`) non si verifica. I plurali di i18next
// (`_one`, `_other`) sono una chiave sola.

type Tree = { [key: string]: string | Tree };

const sources = import.meta.glob('./**/*.{ts,tsx}', { query: '?raw', import: 'default', eager: true }) as Record<string, string>;
const NAMESPACES = ['trainingPlan', 'common', 'nav', 'app', 'settings', 'theme', 'language', 'notFound', 'activities', 'auth', 'errors', 'analytics'];

function leafPaths(tree: Tree, prefix = ''): string[] {
  return Object.entries(tree).flatMap(([key, value]) => (typeof value === 'string' ? [`${prefix}${key}`] : leafPaths(value, `${prefix}${key}.`)));
}

/** Le chiavi usate in un testo sorgente: letterali esatti e prefissi di modelli con `${…}`. */
function usedKeys(source: string): { exact: string[]; prefixes: string[] } {
  const exact = new Set<string>();
  const prefixes = new Set<string>();
  const pattern = new RegExp(`(['"\`])((?:${NAMESPACES.join('|')})\\.[A-Za-z0-9_.\\-/]*(?:\\$\\{[^}]*\\}[A-Za-z0-9_.\\-/]*)*)\\1`, 'g');
  for (const match of source.matchAll(pattern)) {
    const key = match[2] ?? '';
    const cut = key.indexOf('${');
    if (cut === -1) exact.add(key);
    else prefixes.add(key.slice(0, cut));
  }
  return { exact: [...exact], prefixes: [...prefixes] };
}

/** Chiavi che mancano rispetto all'elenco delle foglie di una lingua. */
function missingKeys(used: { exact: string[]; prefixes: string[] }, leaves: readonly string[]): string[] {
  // Una chiave che è solo il tronco di altre (`const BASE = 'trainingPlan.plans'`) vale se ha foglie sotto di sé.
  const has = (key: string) => leaves.includes(key) || leaves.includes(`${key}_one`) || leaves.includes(`${key}_other`) || leaves.some((leaf) => leaf.startsWith(`${key}.`));
  return [...used.exact.filter((key) => !has(key)), ...used.prefixes.filter((prefix) => !leaves.some((leaf) => leaf.startsWith(prefix)))];
}

const featureSources = Object.entries(sources).filter(([path]) => !/\.test\.tsx?$/.test(path) && !path.includes('/testing/'));

describe('chiavi di traduzione della feature training-plan', () => {
  it('i sorgenti sono stati letti (il controllo non gira a vuoto)', () => {
    expect(featureSources.length).toBeGreaterThan(60);
    const total = featureSources.reduce((sum, [, text]) => sum + usedKeys(text).exact.length, 0);
    expect(total).toBeGreaterThan(300);
  });

  it.each([
    ['italiano', leafPaths(it_ as Tree)],
    ['inglese', leafPaths(en as Tree)],
  ])('ogni chiave usata esiste in %s', (_language, leaves) => {
    const missing = featureSources.flatMap(([path, text]) => missingKeys(usedKeys(text), leaves).map((key) => `${path}: ${key}`));
    expect(missing).toEqual([]);
  });

  it('il controllo riconosce una chiave mancante, un plurale e una famiglia dinamica (controllo del controllo)', () => {
    const leaves = ['trainingPlan.a.b', 'trainingPlan.c_one', 'trainingPlan.c_other', 'trainingPlan.sports.run'];
    const used = usedKeys("t('trainingPlan.a.b'); t('trainingPlan.c'); t('trainingPlan.zzz'); t(`trainingPlan.sports.${x}`); t(`trainingPlan.nothing.${x}`)");
    expect(missingKeys(used, leaves)).toEqual(['trainingPlan.zzz', 'trainingPlan.nothing.']);
  });
});
