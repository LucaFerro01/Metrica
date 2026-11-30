using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using OpenIddict.EntityFrameworkCore.Models;
using Metrica.Messaging;

namespace Metrica.Identity;

/// <summary>
/// Database del servizio (schema <c>identity</c>, ruolo <c>identity_svc</c>): utenti (ASP.NET Core Identity senza ruoli),
/// entita' di OpenIddict, collegamento Strava e outbox. I nomi di tabelle e colonne sono in snake_case (convenzione
/// impostata alla registrazione del contesto) e le tabelle hanno nomi ESPLICITI: la convenzione darebbe
/// <c>asp_net_users</c> e <c>open_iddict_*</c> (DEC-013).
/// </summary>
public sealed class IdentityDbContext(DbContextOptions<IdentityDbContext> options)
    : IdentityUserContext<AppUser, Guid>(options), IOutboxDbContext
{
    /// <summary>Schema posseduto dal servizio; ospita anche la tabella di storia delle migrazioni.</summary>
    public const string SchemaName = "identity";

    public const string UsersNormalizedUserNameIndexName = "ux_users_normalized_user_name";
    public const string UsersNormalizedEmailIndexName = "ux_users_normalized_email";
    public const string StravaAthleteIndexName = "ux_strava_connections_athlete_id";

    public DbSet<StravaConnection> StravaConnections => Set<StravaConnection>();

    public DbSet<OutboxMessage> Outbox => Set<OutboxMessage>();

    /// <summary>
    /// Configurazione condivisa da host e factory di progettazione: PostgreSQL, nomi in snake_case e tabella di storia
    /// delle migrazioni nello schema del servizio (esplicita: non dipende dal <c>search_path</c> del ruolo).
    /// Nessun logging dei dati sensibili.
    /// </summary>
    public static DbContextOptionsBuilder Configure(DbContextOptionsBuilder builder, string connectionString) =>
        builder
            .UseNpgsql(connectionString, npgsql => npgsql.MigrationsHistoryTable("__EFMigrationsHistory", SchemaName))
            .UseSnakeCaseNamingConvention();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);   // utenti, claim, login e token di Identity; poi li si rinomina

        modelBuilder.HasDefaultSchema(SchemaName);

        modelBuilder.Entity<AppUser>(entity =>
        {
            entity.ToTable("users");
            entity.Property(u => u.DisplayName).IsRequired();
            entity.Property(u => u.CreatedAt).IsRequired();

            // user_name e' l'id utente: univoco. L'email e' facoltativa (account nati da Strava): l'indice univoco
            // ammette piu' valori nulli (PostgreSQL non considera uguali i NULL) e garantisce l'unicita' delle email
            // quando RequireUniqueEmail e' falso (DEC-013).
            entity.HasIndex(u => u.NormalizedUserName).HasDatabaseName(UsersNormalizedUserNameIndexName).IsUnique();
            entity.HasIndex(u => u.NormalizedEmail).HasDatabaseName(UsersNormalizedEmailIndexName).IsUnique();
        });
        modelBuilder.Entity<IdentityUserClaim<Guid>>().ToTable("user_claims");
        modelBuilder.Entity<IdentityUserLogin<Guid>>().ToTable("user_logins");
        modelBuilder.Entity<IdentityUserToken<Guid>>().ToTable("user_tokens");

        // Entita' di OpenIddict con chiave Guid, senza colonne personalizzate; solo i nomi delle tabelle sono nostri.
        modelBuilder.UseOpenIddict<Guid>();
        modelBuilder.Entity<OpenIddictEntityFrameworkCoreApplication<Guid>>().ToTable("oidc_applications");
        modelBuilder.Entity<OpenIddictEntityFrameworkCoreAuthorization<Guid>>().ToTable("oidc_authorizations");
        modelBuilder.Entity<OpenIddictEntityFrameworkCoreScope<Guid>>().ToTable("oidc_scopes");
        modelBuilder.Entity<OpenIddictEntityFrameworkCoreToken<Guid>>().ToTable("oidc_tokens");

        modelBuilder.Entity<StravaConnection>(entity =>
        {
            entity.ToTable("strava_connections");
            entity.HasKey(c => c.UserId);
            entity.Property(c => c.UserId).ValueGeneratedNever();
            entity.Property(c => c.AthleteId).IsRequired();
            entity.Property(c => c.AccessTokenEnc).HasColumnType("bytea").IsRequired();
            entity.Property(c => c.RefreshTokenEnc).HasColumnType("bytea").IsRequired();
            entity.Property(c => c.KeyId).HasColumnType("text").IsRequired();
            entity.Property(c => c.ExpiresAt).IsRequired();
            entity.Property(c => c.Scope).HasColumnType("text").IsRequired();
            entity.Property(c => c.LinkedAt).IsRequired();

            // Un atleta non puo' essere collegato a due utenti.
            entity.HasIndex(c => c.AthleteId).IsUnique().HasDatabaseName(StravaAthleteIndexName);

            // Un solo collegamento per utente; si cancella insieme all'utente.
            entity.HasOne<AppUser>().WithOne().HasForeignKey<StravaConnection>(c => c.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.ApplyOutbox();
    }
}
