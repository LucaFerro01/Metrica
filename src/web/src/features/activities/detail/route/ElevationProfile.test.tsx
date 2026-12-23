import { render, screen } from '@testing-library/react';
import { beforeAll, describe, expect, it, vi } from 'vitest';
import { i18n, initI18n } from '@/shared/i18n';
import { routeDetail } from '@/test/syntheticRoute';
import { ElevationProfile } from './ElevationProfile';
import { buildTrack } from './trackModel';

const received = vi.hoisted(() => ({ data: [] as { index: number }[] }));

vi.mock('./ElevationChart', () => ({
  default: ({ data }: { data: { index: number }[] }) => {
    received.data = data;
    return <p>grafico</p>;
  },
}));

beforeAll(async () => {
  await initI18n();
  await i18n.changeLanguage('it');
});

describe('ElevationProfile', () => {
  it('passa al grafico al più 1000 punti, primo e ultimo compresi', async () => {
    render(<ElevationProfile track={buildTrack(routeDetail(5000))!} cursor={null} onCursor={() => undefined} />);
    expect(await screen.findByText('grafico')).toBeInTheDocument();
    expect(received.data.length).toBeGreaterThan(900);
    expect(received.data.length).toBeLessThanOrEqual(1000);
    expect(received.data[0]?.index).toBe(0);
    expect(received.data.at(-1)?.index).toBe(4999);
  });
});
