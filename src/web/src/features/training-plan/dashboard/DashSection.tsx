import { useId, type ReactNode } from 'react';

/** Una sezione della Dashboard: regione con nome (il suo h2), così si raggiunge e si legge a salti con la tecnologia assistiva. */
export function DashSection({ title, children }: { title: string; children: ReactNode }) {
  const headingId = useId();
  return (
    <section aria-labelledby={headingId} className="flex min-w-0 flex-col gap-3 border-t border-border pt-6 first:border-t-0 first:pt-0">
      <h2 id={headingId} className="text-lg font-semibold">
        {title}
      </h2>
      {children}
    </section>
  );
}

/** Una voce del riepilogo (termine e valore): il valore può avere più paragrafi, ciascuno una frase. */
export function Fact({ term, children }: { term: string; children: ReactNode }) {
  return (
    <div className="min-w-0 rounded-lg border border-border bg-surface p-3">
      <dt className="text-sm text-muted">{term}</dt>
      <dd className="m-0 mt-1 flex min-w-0 flex-col gap-1 break-words">{children}</dd>
    </div>
  );
}
