export interface TooltipRow {
  name: string;
  value: string;
  color: string;
}

/** Riquadro dei valori al passaggio o alla selezione di un punto: titolo e una riga per serie, con il colore come aiuto, non come unico segnale. */
export function TooltipBox({ title, rows }: { title: string; rows: readonly TooltipRow[] }) {
  return (
    <div className="rounded-lg border border-border bg-surface p-3 text-sm text-foreground shadow-md">
      <p className="mb-1 font-medium">{title}</p>
      <ul className="space-y-0.5">
        {rows.map((row) => (
          <li key={row.name} className="flex items-center gap-2">
            <span aria-hidden="true" className="inline-block size-2.5 rounded-full" style={{ backgroundColor: row.color }} />
            <span>
              {row.name}: {row.value}
            </span>
          </li>
        ))}
      </ul>
    </div>
  );
}
