using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Metrica.Analytics.Formulas;

namespace Metrica.Analytics;

/// <summary>Esito della scrittura di un valore del profilo.</summary>
internal enum PutStatus
{
    /// <summary>Nuovo valore (201).</summary>
    Created,

    /// <summary>Valore sostituito alla stessa data (200).</summary>
    Replaced,

    /// <summary>Stessa richiesta gia' applicata: nessuna modifica, nessun ricalcolo (200).</summary>
    Unchanged,

    /// <summary>La FC a riposo resterebbe non inferiore alla FC massima in vigore.</summary>
    Inconsistent,

    /// <summary>L'utente ha gia' <see cref="ProfileLimits.MaxValuesPerKind"/> valori di quel tipo: un valore nuovo non si accetta (uno alla stessa data si puo' ancora correggere).</summary>
    LimitReached,
}

internal enum DeleteStatus
{
    Deleted,
    NotFound,
    Inconsistent,
}

internal enum ConfirmStatus
{
    Confirmed,
    NotFound,
    NotPending,
    ValueInvalid,
    LimitReached,
}

internal enum RejectStatus
{
    Rejected,
    NotFound,
    NotPending,
}

/// <summary>
/// Lettura e modifica del profilo fisiologico e delle proposte di soglia di un utente (REQ-006, REQ-007, REQ-008; DEC-015, DEC-016).
/// Ogni metodo lavora SOLO sull'utente indicato dal chiamante (quello del token): nessun id di valore o di proposta e' cercato senza
/// <c>user_id</c>.
/// </summary>
/// <remarks>
/// <para><b>Transazione e blocco.</b> Ogni modifica apre una transazione, prende il blocco per utente (<see cref="UserLocks"/>, lo stesso di
/// <see cref="ThresholdProposalUpdater"/>) e rilegge lo stato sotto blocco: due modifiche dello stesso utente (due PUT sulla stessa chiave, due
/// conferme, una conferma e un rifiuto, un PUT di FC massima e uno di FC a riposo) sono seriali, quindi nessuna lascia il profilo incoerente
/// ne' crea valori o lavori doppi. Il valore, il lavoro di ricalcolo e lo stato della proposta si confermano insieme o per niente.</para>
/// <para><b>Ricalcolo.</b> Ogni aggiunta, correzione o cancellazione di un valore, salvo l'altezza (che nessun calcolo usa), crea un lavoro
/// (vedi <see cref="RecomputeRequests"/>); una richiesta identica a quella gia' applicata non cambia nulla e non crea lavori.</para>
/// <para><b>Proposte.</b> La conferma crea (o sostituisce) il valore di profilo con <c>valid_from</c> = oggi UTC e segna la proposta
/// <c>confirmed</c>; il rifiuto la segna <c>rejected</c> (il calcolo non riporpone lo stesso <c>basis_hash</c>). Una proposta <c>pending</c> dello
/// stesso tipo il cui valore coincide con la soglia in vigore dopo una modifica diventa <c>superseded</c>: non ha piu' senso proporla.</para>
/// <para>Contiene dati sulla salute: nessun log, nessun valore nei messaggi di errore.</para>
/// </remarks>
internal sealed class ProfileService(AnalyticsDbContext db, TimeProvider clock, RecomputeRequests recompute)
{
    /// <summary>Tolleranza oltre la quale una proposta in attesa non coincide con la soglia in vigore (come nel calcolo delle proposte).</summary>
    private static double ToleranceOf(string kind) =>
        kind == ProposalKinds.Ftp ? ThresholdProposals.FtpToleranceWatts : ThresholdProposals.HeartRateToleranceBpm;

    /// <summary>Numero massimo di proposte restituite dall'elenco.</summary>
    public const int MaxListedProposals = 100;

    /// <summary>Oggi, giorno UTC (orologio iniettato).</summary>
    public DateOnly Today => DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);

    public async Task<ProfileResponse> GetAsync(Guid userId, DateOnly on, CancellationToken ct)
    {
        var values = await db.ProfileValues.AsNoTracking().Where(v => v.UserId == userId).ToListAsync(ct);
        var kinds = ProfileLimits.KindOrder.Select(kind =>
        {
            var history = values.Where(v => v.Kind == kind).OrderBy(v => v.ValidFrom).ToList();
            return new ProfileKindState(kind, ProfileLimits.UnitOf(kind), InForce(history, on), [.. history.Select(ToEntry)]);
        }).ToList();
        var pending = await db.ThresholdProposals.AsNoTracking()
            .Where(p => p.UserId == userId && p.Status == ProposalStatuses.Pending)
            .OrderByDescending(p => p.CreatedAt).ThenBy(p => p.Id)
            .ToListAsync(ct);
        return new ProfileResponse(on, kinds, [.. pending.Select(ToEntry)]);
    }

    public async Task<ProposalList> ListProposalsAsync(Guid userId, CancellationToken ct)
    {
        var proposals = await db.ThresholdProposals.AsNoTracking()
            .Where(p => p.UserId == userId)
            .OrderByDescending(p => p.CreatedAt).ThenBy(p => p.Id)
            .Take(MaxListedProposals)
            .ToListAsync(ct);
        return new ProposalList([.. proposals.Select(ToEntry)]);
    }

    /// <summary>Crea o sostituisce il valore del tipo alla data indicata; i valori sono gia' convalidati (intervalli e formati).</summary>
    public async Task<(PutStatus Status, ProfileValueEntry? Entry)> PutValueAsync(
        Guid userId, string kind, DateOnly validFrom, double? number, string? text, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await UserLocks.AcquireAsync(db, userId, ct);
        var now = Now();

        var (status, value) = await ApplyValueAsync(userId, kind, validFrom, number, text, now, ct);
        if (status is PutStatus.Inconsistent or PutStatus.LimitReached)
        {
            return (status, null);
        }

        if (status != PutStatus.Unchanged)
        {
            await db.SaveChangesAsync(ct);
            await SupersedeCoincidingProposalsAsync(userId, kind, now, ct);
        }

        await transaction.CommitAsync(ct);
        return (status, ToEntry(value!));
    }

    public async Task<DeleteStatus> DeleteValueAsync(Guid userId, Guid id, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await UserLocks.AcquireAsync(db, userId, ct);
        var now = Now();

        // Il proprietario e' nella stessa condizione dell'id: il valore di un altro utente e' "non trovato", come uno inesistente.
        var value = await db.ProfileValues.FirstOrDefaultAsync(v => v.Id == id && v.UserId == userId, ct);
        if (value is null)
        {
            return DeleteStatus.NotFound;
        }

        var all = await db.ProfileValues.Where(v => v.UserId == userId && v.Kind == value.Kind).ToListAsync(ct);
        var remaining = all.Where(v => v.Id != value.Id).ToList();
        if (!await IsConsistentAsync(userId, value.Kind, remaining, ct))
        {
            return DeleteStatus.Inconsistent;
        }

        if (value.Kind != ProfileKinds.Height)
        {
            var (from, to) = RecomputeRequests.CoveredBy(all.Select(v => v.ValidFrom), value.ValidFrom);
            recompute.Request(userId, RecomputeRequests.ProfileReasonPrefix + value.Kind, from, to, now);
        }

        db.ProfileValues.Remove(value);
        await db.SaveChangesAsync(ct);
        await SupersedeCoincidingProposalsAsync(userId, value.Kind, now, ct);
        await transaction.CommitAsync(ct);
        return DeleteStatus.Deleted;
    }

    /// <summary>Conferma una proposta in attesa: crea il valore da oggi (UTC) con il valore proposto e segna la proposta <c>confirmed</c>.</summary>
    public async Task<(ConfirmStatus Status, ProposalConfirmation? Result)> ConfirmAsync(Guid userId, Guid id, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await UserLocks.AcquireAsync(db, userId, ct);
        var now = Now();

        var proposal = await db.ThresholdProposals.FirstOrDefaultAsync(p => p.Id == id && p.UserId == userId, ct);
        if (proposal is null)
        {
            return (ConfirmStatus.NotFound, null);
        }

        if (proposal.Status != ProposalStatuses.Pending)
        {
            return (ConfirmStatus.NotPending, null);
        }

        // Le proposte sono di FTP e FC massima: un valore fuori dai limiti del profilo (stima assurda) non si applica, resta in attesa.
        if (proposal.Kind is not (ProposalKinds.Ftp or ProposalKinds.HeartRateMax) || !ProfileLimits.IsPlausible(proposal.Kind, proposal.ValueNumber))
        {
            return (ConfirmStatus.ValueInvalid, null);
        }

        var (status, value) = await ApplyValueAsync(userId, proposal.Kind, Today, proposal.ValueNumber, null, now, ct);
        if (status == PutStatus.LimitReached)
        {
            return (ConfirmStatus.LimitReached, null);
        }

        if (status == PutStatus.Inconsistent)
        {
            return (ConfirmStatus.ValueInvalid, null);
        }

        proposal.Status = ProposalStatuses.Confirmed;
        proposal.DecidedAt = now;
        await db.SaveChangesAsync(ct);
        await SupersedeCoincidingProposalsAsync(userId, proposal.Kind, now, ct);
        await transaction.CommitAsync(ct);
        return (ConfirmStatus.Confirmed, new ProposalConfirmation(ToEntry(proposal), ToEntry(value!)));
    }

    /// <summary>Rifiuta una proposta in attesa: non si riporpone per gli stessi dati (<c>basis_hash</c>).</summary>
    public async Task<(RejectStatus Status, ProposalEntry? Entry)> RejectAsync(Guid userId, Guid id, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await UserLocks.AcquireAsync(db, userId, ct);

        var proposal = await db.ThresholdProposals.FirstOrDefaultAsync(p => p.Id == id && p.UserId == userId, ct);
        if (proposal is null)
        {
            return (RejectStatus.NotFound, null);
        }

        if (proposal.Status != ProposalStatuses.Pending)
        {
            return (RejectStatus.NotPending, null);
        }

        proposal.Status = ProposalStatuses.Rejected;
        proposal.DecidedAt = Now();
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return (RejectStatus.Rejected, ToEntry(proposal));
    }

    /// <summary>
    /// Applica la scrittura al contesto (senza salvare): sostituisce il valore alla stessa data o ne aggiunge uno, verifica la coerenza tra
    /// FC a riposo e massima e aggiunge il lavoro di ricalcolo. Va chiamato dentro la transazione e sotto il blocco per utente.
    /// </summary>
    private async Task<(PutStatus Status, ProfileValue? Value)> ApplyValueAsync(
        Guid userId, string kind, DateOnly validFrom, double? number, string? text, DateTimeOffset now, CancellationToken ct)
    {
        var values = await db.ProfileValues.Where(v => v.UserId == userId && v.Kind == kind).ToListAsync(ct);
        var existing = values.FirstOrDefault(v => v.ValidFrom == validFrom);
        if (existing is not null && existing.ValueNumber == number && existing.ValueText == text)
        {
            return (PutStatus.Unchanged, existing);
        }

        // Tetto per (utente, tipo): lo storico di un tipo non cresce senza limite (ogni valore pesa sul costo di ogni calcolo e di ogni lettura).
        if (existing is null && values.Count >= ProfileLimits.MaxValuesPerKind)
        {
            return (PutStatus.LimitReached, null);
        }

        var after = values.Where(v => v.ValidFrom != validFrom)
            .Append(new ProfileValue { Kind = kind, ValidFrom = validFrom, ValueNumber = number, ValueText = text })
            .ToList();
        if (!await IsConsistentAsync(userId, kind, after, ct))
        {
            return (PutStatus.Inconsistent, null);
        }

        ProfileValue value;
        if (existing is not null)
        {
            existing.ValueNumber = number;
            existing.ValueText = text;
            value = existing;
        }
        else
        {
            value = new ProfileValue { Id = Guid.NewGuid(), UserId = userId, Kind = kind, ValidFrom = validFrom, ValueNumber = number, ValueText = text, CreatedAt = now };
            db.ProfileValues.Add(value);
        }

        // L'altezza non entra in nessun calcolo (le stime la usano solo in lettura): nessun ricalcolo.
        if (kind != ProfileKinds.Height)
        {
            var (from, to) = RecomputeRequests.CoveredBy(after.Select(v => v.ValidFrom), validFrom);
            recompute.Request(userId, RecomputeRequests.ProfileReasonPrefix + kind, from, to, now);
        }

        return (existing is not null ? PutStatus.Replaced : PutStatus.Created, value);
    }

    /// <summary>
    /// <c>true</c> se, con <paramref name="after"/> come valori del tipo, la FC a riposo resta inferiore alla FC massima in ogni data; per gli
    /// altri tipi non c'e' un vincolo incrociato. L'altro tipo si legge dal database (stesso utente).
    /// </summary>
    private async Task<bool> IsConsistentAsync(Guid userId, string kind, IReadOnlyCollection<ProfileValue> after, CancellationToken ct)
    {
        if (kind is not (ProfileKinds.HeartRateMax or ProfileKinds.HeartRateRest))
        {
            return true;
        }

        var otherKind = kind == ProfileKinds.HeartRateMax ? ProfileKinds.HeartRateRest : ProfileKinds.HeartRateMax;
        var other = await db.ProfileValues.AsNoTracking()
            .Where(v => v.UserId == userId && v.Kind == otherKind && v.ValueNumber != null)
            .Select(v => new { v.ValidFrom, Value = v.ValueNumber!.Value })
            .ToListAsync(ct);
        (DateOnly, double)[] mine = [.. after.Where(v => v.ValueNumber is not null).Select(v => (v.ValidFrom, v.ValueNumber!.Value))];
        (DateOnly, double)[] theirs = [.. other.Select(v => (v.ValidFrom, v.Value))];
        return kind == ProfileKinds.HeartRateMax
            ? ProfileLimits.IsHeartRateConsistent(mine, theirs)
            : ProfileLimits.IsHeartRateConsistent(theirs, mine);
    }

    /// <summary>
    /// Dopo una modifica della FTP o della FC massima, le proposte in attesa dello stesso tipo il cui valore coincide con la soglia in vigore
    /// oggi (entro la stessa tolleranza del calcolo) diventano <c>superseded</c>: l'atleta ha gia' quella soglia.
    /// </summary>
    private async Task SupersedeCoincidingProposalsAsync(Guid userId, string kind, DateTimeOffset now, CancellationToken ct)
    {
        if (kind is not (ProposalKinds.Ftp or ProposalKinds.HeartRateMax))
        {
            return;
        }

        var values = await db.ProfileValues.AsNoTracking().Where(v => v.UserId == userId && v.Kind == kind).ToListAsync(ct);
        if (ProfileInForce.Resolve(values, Today).Number(kind) is not { } current)
        {
            return;
        }

        var tolerance = ToleranceOf(kind);
        await db.ThresholdProposals
            .Where(p => p.UserId == userId && p.Kind == kind && p.Status == ProposalStatuses.Pending
                && Math.Abs(p.ValueNumber - current) <= tolerance)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, ProposalStatuses.Superseded).SetProperty(p => p.DecidedAt, now), ct);
    }

    private DateTimeOffset Now()
    {
        var now = clock.GetUtcNow();
        return new DateTimeOffset(now.UtcTicks - (now.UtcTicks % (TimeSpan.TicksPerMillisecond / 1000)), TimeSpan.Zero);
    }

    /// <summary>Valore in vigore alla data: l'ultimo con <c>valid_from</c> non successivo; prima del primo vale il primo (DEC-015).</summary>
    private static ProfileValueEntry? InForce(IReadOnlyList<ProfileValue> sortedHistory, DateOnly on) =>
        sortedHistory.Count == 0 ? null : ToEntry(sortedHistory.LastOrDefault(v => v.ValidFrom <= on) ?? sortedHistory[0]);

    private static ProfileValueEntry ToEntry(ProfileValue v) => new(v.Id, v.Kind, v.ValidFrom, v.ValueNumber, v.ValueText);

    private static ProposalEntry ToEntry(ThresholdProposal p) =>
        new(p.Id, p.Kind, p.ValueNumber, p.Confidence, p.Status, ExplanationOf(p.Basis), p.CreatedAt, p.DecidedAt);

    /// <summary>La spiegazione salvata (oggetto JSON di codici e numeri) come dizionario; un valore non leggibile da' un dizionario vuoto.</summary>
    private static Dictionary<string, object> ExplanationOf(string basis)
    {
        try
        {
            using var document = JsonDocument.Parse(basis);
            return document.RootElement.ValueKind == JsonValueKind.Object
                ? document.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => (object)p.Value.Clone(), StringComparer.Ordinal)
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
