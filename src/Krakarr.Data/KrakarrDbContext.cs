using Krakarr.Core.Domain;
using Krakarr.Core.Plugins;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Krakarr.Data;

public class KrakarrDbContext(DbContextOptions<KrakarrDbContext> options) : DbContext(options)
{
    public const string SqliteProviderName = "Microsoft.EntityFrameworkCore.Sqlite";

    private static readonly JsonSerializerOptions JsonColumn = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public DbSet<User> Users => Set<User>();
    public DbSet<UserPasskey> UserPasskeys => Set<UserPasskey>();
    public DbSet<UserRecoveryCode> UserRecoveryCodes => Set<UserRecoveryCode>();
    public DbSet<SettingEntry> Settings => Set<SettingEntry>();
    public DbSet<Library> Libraries => Set<Library>();
    public DbSet<RootFolder> RootFolders => Set<RootFolder>();
    public DbSet<QualityProfile> QualityProfiles => Set<QualityProfile>();
    public DbSet<CustomFormat> CustomFormats => Set<CustomFormat>();
    public DbSet<Indexer> Indexers => Set<Indexer>();
    public DbSet<Movie> Movies => Set<Movie>();
    public DbSet<MovieFile> MovieFiles => Set<MovieFile>();
    public DbSet<MovieCollection> MovieCollections => Set<MovieCollection>();
    public DbSet<Series> Series => Set<Series>();
    public DbSet<Season> Seasons => Set<Season>();
    public DbSet<Episode> Episodes => Set<Episode>();
    public DbSet<EpisodeFile> EpisodeFiles => Set<EpisodeFile>();
    public DbSet<SubtitleFile> SubtitleFiles => Set<SubtitleFile>();
    public DbSet<Download> Downloads => Set<Download>();
    public DbSet<HistoryEntry> History => Set<HistoryEntry>();
    public DbSet<BlocklistEntry> Blocklist => Set<BlocklistEntry>();
    public DbSet<MediaRequest> MediaRequests => Set<MediaRequest>();
    public DbSet<MediaSubscription> MediaSubscriptions => Set<MediaSubscription>();
    public DbSet<NotificationDismissal> NotificationDismissals => Set<NotificationDismissal>();
    public DbSet<WatchedMovie> WatchedMovies => Set<WatchedMovie>();
    public DbSet<AlternateTitle> AlternateTitles => Set<AlternateTitle>();
    public DbSet<PushSubscription> PushSubscriptions => Set<PushSubscription>();
    public DbSet<NotificationAgent> NotificationAgents => Set<NotificationAgent>();
    public DbSet<TranscodeJob> TranscodeJobs => Set<TranscodeJob>();
    public DbSet<TranscodeStat> TranscodeStats => Set<TranscodeStat>();

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        AssignDefaultLibraries();
        var telemetry = ChangeTelemetry.Collect(this);
        var result = base.SaveChanges(acceptAllChangesOnSuccess);
        ChangeTelemetry.Record(telemetry);
        return result;
    }

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        AssignDefaultLibraries();
        var telemetry = ChangeTelemetry.Collect(this);
        var result = await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        ChangeTelemetry.Record(telemetry);
        return result;
    }

    /// <summary>New rows saved without a library go to the first library of their media type.</summary>
    private void AssignDefaultLibraries()
    {
        Dictionary<MediaType, int>? first = null;
        int FirstLibrary(MediaType type)
        {
            first ??= [];
            if (first.TryGetValue(type, out var id)) return id;
            id = Libraries.AsNoTracking().Where(l => l.MediaType == type).OrderBy(l => l.SortOrder).ThenBy(l => l.Id).Select(l => l.Id).FirstOrDefault();
            if (id == 0) throw new InvalidOperationException($"There is no {(type == MediaType.Series ? "series" : "movie")} library; add one in Settings → Libraries");
            return first[type] = id;
        }

        foreach (var entry in ChangeTracker.Entries())
        {
            if (entry.State != EntityState.Added) continue;
            switch (entry.Entity)
            {
                case RootFolder { LibraryId: 0, Library: null } r: r.LibraryId = FirstLibrary(r.MediaType); break;
                case Movie { LibraryId: 0, Library: null } m: m.LibraryId = FirstLibrary(MediaType.Movie); break;
                case Series { LibraryId: 0, Library: null } x: x.LibraryId = FirstLibrary(MediaType.Series); break;
            }
        }
    }

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        if (Database.ProviderName == SqliteProviderName)
        {
            // SQLite cannot order/compare DateTimeOffset natively; store as sortable binary ticks.
            configurationBuilder.Properties<DateTimeOffset>().HaveConversion<DateTimeOffsetToBinaryConverter>();
            configurationBuilder.Properties<DateTimeOffset?>().HaveConversion<DateTimeOffsetToBinaryConverter>();
        }
    }

    private static ValueConverter<List<T>, string> JsonListConverter<T>() => new(
        v => JsonSerializer.Serialize(v, JsonColumn),
        v => JsonSerializer.Deserialize<List<T>>(v, JsonColumn) ?? new List<T>());

    private static ValueComparer<List<T>> JsonListComparer<T>() => new(
        (a, b) => (a ?? new List<T>()).SequenceEqual(b ?? new List<T>()),
        v => v.Aggregate(0, (h, x) => HashCode.Combine(h, x!.GetHashCode())),
        v => v.ToList());

    /// <summary>Stored as a JSON text column: replaced as a whole and never queried into.</summary>
    private static void HasPluginValues(PropertyBuilder<PluginValues> property) => property.HasConversion(
        v => JsonSerializer.Serialize(v, JsonColumn),
        v => JsonSerializer.Deserialize<PluginValues>(v, JsonColumn) ?? new PluginValues(),
        new ValueComparer<PluginValues>((a, b) => ReferenceEquals(a, b), v => v.Count, v => v));

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<User>(e =>
        {
            e.HasIndex(x => x.Username).IsUnique();
            e.Property(x => x.Username).HasMaxLength(100);
            e.Property(x => x.SecurityStamp).HasMaxLength(64);
            e.Property(x => x.MediaServerAccounts).HasDefaultValueSql("'{}'").HasConversion(
                v => JsonSerializer.Serialize(v, JsonColumn),
                v => JsonSerializer.Deserialize<Dictionary<string, string>>(v, JsonColumn) ?? new Dictionary<string, string>(),
                new ValueComparer<Dictionary<string, string>>(
                    (a, b) => (a ?? new()).Count == (b ?? new()).Count && !(a ?? new()).Except(b ?? new()).Any(),
                    v => v.Aggregate(0, (h, x) => h ^ HashCode.Combine(x.Key, x.Value)),
                    v => new(v)));
            e.Property(x => x.DashboardLayout).HasMaxLength(4000);
            e.Property(x => x.TotpSecret).HasMaxLength(1000);
        });

        modelBuilder.Entity<UserRecoveryCode>(e =>
        {
            e.Property(x => x.CodeHash).HasMaxLength(32);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<UserPasskey>(e =>
        {
            e.Property(x => x.CredentialId).HasMaxLength(1023);
            e.HasIndex(x => x.CredentialId).IsUnique();
            e.Property(x => x.PublicKey).HasMaxLength(2048);
            e.Property(x => x.Transports).HasMaxLength(200);
            e.Property(x => x.Name).HasMaxLength(100);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SettingEntry>(e =>
        {
            e.HasKey(x => x.Key);
            e.Property(x => x.Key).HasMaxLength(100);
        });

        modelBuilder.Entity<Library>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(Library.MaxNameLength);
            e.HasIndex(x => x.Name).IsUnique();
            e.Property(x => x.Icon).HasMaxLength(Library.MaxIconLength);
            e.HasOne<QualityProfile>().WithMany().HasForeignKey(x => x.DefaultQualityProfileId).OnDelete(DeleteBehavior.SetNull);
            e.HasMany(x => x.RootFolders).WithOne(x => x.Library).HasForeignKey(x => x.LibraryId).OnDelete(DeleteBehavior.Cascade);
            e.Property(x => x.SearchCategories).HasConversion(JsonListConverter<int>(), JsonListComparer<int>());
            // Every new database starts with a movie and a series library; they are ordinary libraries after that.
            e.HasData(
                new Library { Id = Library.SeededMovies, Name = "Movies", MediaType = MediaType.Movie, Icon = "film", SortOrder = 0 },
                new Library { Id = Library.SeededSeries, Name = "Series", MediaType = MediaType.Series, Icon = "tv", SortOrder = 1 });
        });

        modelBuilder.Entity<RootFolder>(e => e.HasIndex(x => x.Path).IsUnique());

        modelBuilder.Entity<Indexer>(e =>
        {
            e.HasIndex(x => x.Name).IsUnique();
            e.Property(x => x.Type).HasMaxLength(Indexer.MaxTypeLength);
            HasPluginValues(e.Property(x => x.Settings));
        });

        // Stored as JSON text columns: read as a whole, never queried into.
        modelBuilder.Entity<QualityProfile>(e => e.Property(x => x.FormatScores)
            .HasConversion(JsonListConverter<ProfileFormatScore>(), JsonListComparer<ProfileFormatScore>())
            .HasDefaultValue(new List<ProfileFormatScore>()));

        modelBuilder.Entity<CustomFormat>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(100);
            e.HasIndex(x => x.Name).IsUnique();
            e.Property(x => x.Specifications).HasConversion(JsonListConverter<CustomFormatSpecification>(), JsonListComparer<CustomFormatSpecification>());
        });

        modelBuilder.Entity<Movie>(e =>
        {
            e.HasIndex(x => x.TmdbId).IsUnique();
            e.HasIndex(x => x.ImdbId);
            e.HasOne(x => x.QualityProfile).WithMany().HasForeignKey(x => x.QualityProfileId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x => x.MovieFile).WithOne().HasForeignKey<Movie>(x => x.MovieFileId).OnDelete(DeleteBehavior.SetNull);
            // Stored as a JSON text column: read as a whole, never queried into.
            e.Property(x => x.ReleaseDates)
                .HasConversion(
                    v => JsonSerializer.Serialize(v, JsonColumn),
                    v => JsonSerializer.Deserialize<List<MovieReleaseDate>>(v, JsonColumn) ?? new List<MovieReleaseDate>(),
                    new ValueComparer<List<MovieReleaseDate>>(
                        (a, b) => (a ?? new List<MovieReleaseDate>()).SequenceEqual(b ?? new List<MovieReleaseDate>()),
                        v => v.Aggregate(0, (h, d) => HashCode.Combine(h, d.GetHashCode())),
                        v => v.ToList()))
                .HasDefaultValue(new List<MovieReleaseDate>());
            e.HasIndex(x => x.InCinemas);
            e.HasIndex(x => x.DigitalRelease);
            e.HasIndex(x => x.PhysicalRelease);
            e.HasOne(x => x.Collection).WithMany().HasForeignKey(x => x.CollectionId).OnDelete(DeleteBehavior.SetNull);
            e.HasIndex(x => x.CollectionId);
            e.HasOne(x => x.Library).WithMany().HasForeignKey(x => x.LibraryId).OnDelete(DeleteBehavior.Restrict);
            ConfigureOmdb(e);
        });

        modelBuilder.Entity<MovieCollection>(e => e.HasIndex(x => x.TmdbId).IsUnique());

        modelBuilder.Entity<MovieFile>(e =>
        {
            e.HasIndex(x => x.MovieId);
            e.Property(x => x.EmbeddedSubtitles).HasMaxLength(512);
            e.Property(x => x.MediaInfo).HasMaxLength(2048);
        });

        modelBuilder.Entity<Series>(e =>
        {
            e.HasIndex(x => x.TmdbId).IsUnique();
            e.HasIndex(x => x.TvdbId);
            e.HasOne(x => x.QualityProfile).WithMany().HasForeignKey(x => x.QualityProfileId).OnDelete(DeleteBehavior.Restrict);
            e.HasMany(x => x.Seasons).WithOne().HasForeignKey(x => x.SeriesId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.Episodes).WithOne().HasForeignKey(x => x.SeriesId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Library).WithMany().HasForeignKey(x => x.LibraryId).OnDelete(DeleteBehavior.Restrict);
            ConfigureOmdb(e);
        });

        modelBuilder.Entity<Season>(e => e.HasIndex(x => new { x.SeriesId, x.SeasonNumber }).IsUnique());

        modelBuilder.Entity<Episode>(e =>
        {
            e.HasIndex(x => new { x.SeriesId, x.SeasonNumber, x.EpisodeNumber });
            e.HasIndex(x => x.AirDate);
            e.HasIndex(x => x.TmdbId);
            e.HasIndex(x => x.TvdbId);
            // Also serves the foreign key; covers "first episode of a file" lookups (wanted subtitles, labels).
            e.HasIndex(x => new { x.EpisodeFileId, x.EpisodeNumber });
            e.HasOne(x => x.EpisodeFile).WithMany().HasForeignKey(x => x.EpisodeFileId).OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<EpisodeFile>(e =>
        {
            // Also serves the foreign key; matches the series/season order of the wanted-subtitles list.
            e.HasIndex(x => new { x.SeriesId, x.SeasonNumber });
            e.Property(x => x.EmbeddedSubtitles).HasMaxLength(512);
            e.Property(x => x.MediaInfo).HasMaxLength(2048);
            e.HasOne<Series>().WithMany().HasForeignKey(x => x.SeriesId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SubtitleFile>(e =>
        {
            e.Property(x => x.Language).HasMaxLength(16);
            e.Property(x => x.Provider).HasMaxLength(32);
            e.Property(x => x.SyncNote).HasMaxLength(512);
            e.HasOne<MovieFile>().WithMany().HasForeignKey(x => x.MovieFileId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<EpisodeFile>().WithMany().HasForeignKey(x => x.EpisodeFileId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => x.MovieFileId);
            e.HasIndex(x => x.EpisodeFileId);
        });

        modelBuilder.Entity<Download>(e =>
        {
            e.HasIndex(x => x.InfoHash).IsUnique();
            e.HasIndex(x => x.MovieId);
            e.HasIndex(x => x.SeriesId);
            e.Property(x => x.InfoHash).HasMaxLength(64);
            e.Property(x => x.Client).HasMaxLength(32).HasDefaultValue(DownloadClients.Embedded);
        });

        modelBuilder.Entity<HistoryEntry>(e =>
        {
            e.HasIndex(x => x.Date);
            e.HasIndex(x => x.MovieId);
            e.Ignore(x => x.Notice);
        });

        modelBuilder.Entity<BlocklistEntry>(e =>
        {
            e.Property(x => x.SourceTitle).HasMaxLength(1000);
            e.Property(x => x.InfoHash).HasMaxLength(64);
            e.Property(x => x.Indexer).HasMaxLength(200);
            e.Property(x => x.Reason).HasMaxLength(1000);
            e.HasIndex(x => x.Date);
            e.HasIndex(x => x.MovieId);
            e.HasIndex(x => x.SeriesId);
            e.HasOne<Movie>().WithMany().HasForeignKey(x => x.MovieId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Series>().WithMany().HasForeignKey(x => x.SeriesId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<MediaRequest>(e =>
        {
            e.Property(x => x.Title).HasMaxLength(500);
            e.Property(x => x.PosterUrl).HasMaxLength(500);
            e.Property(x => x.DeclineReason).HasMaxLength(500);
            e.Property(x => x.EpisodeTitle).HasMaxLength(500);
            e.Property(x => x.QualityProfileName).HasMaxLength(200);
            e.HasIndex(x => new { x.MediaType, x.TmdbId });
            e.HasIndex(x => new { x.Status, x.RequestedAt });
            e.HasIndex(x => new { x.RequestedById, x.ResultUnseen });
            e.HasIndex(x => x.MovieId);
            e.HasIndex(x => x.SeriesId);
            e.HasIndex(x => x.QualityProfileId);
            // Deleting a user deletes their requests; deleting whoever processed one, the title, or the profile keeps history.
            e.HasOne(x => x.RequestedBy).WithMany().HasForeignKey(x => x.RequestedById).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.ProcessedBy).WithMany().HasForeignKey(x => x.ProcessedById).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(x => x.Movie).WithMany().HasForeignKey(x => x.MovieId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(x => x.Series).WithMany().HasForeignKey(x => x.SeriesId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(x => x.QualityProfile).WithMany().HasForeignKey(x => x.QualityProfileId).OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<MediaSubscription>(e =>
        {
            // NULLs are distinct in unique indexes (SQLite and PostgreSQL), so each pair only constrains its own kind.
            e.HasIndex(x => new { x.UserId, x.MovieId }).IsUnique();
            e.HasIndex(x => new { x.UserId, x.SeriesId }).IsUnique();
            e.HasIndex(x => x.MovieId);
            e.HasIndex(x => x.SeriesId);
            // Removing the user or the title removes the subscription.
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Movie).WithMany().HasForeignKey(x => x.MovieId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Series).WithMany().HasForeignKey(x => x.SeriesId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AlternateTitle>(e =>
        {
            e.Property(x => x.Title).HasMaxLength(AlternateTitle.MaxTitleLength);
            e.Property(x => x.NormalizedTitle).HasMaxLength(AlternateTitle.MaxTitleLength);
            e.Property(x => x.Language).HasMaxLength(16);
            e.HasIndex(x => x.NormalizedTitle);
            e.HasIndex(x => x.MovieId);
            e.HasIndex(x => x.SeriesId);
            // Removing the title removes its alternate titles.
            e.HasOne<Movie>().WithMany(x => x.AlternateTitles).HasForeignKey(x => x.MovieId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Series>().WithMany(x => x.AlternateTitles).HasForeignKey(x => x.SeriesId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<NotificationDismissal>(e =>
        {
            e.Property(x => x.NotificationId).HasMaxLength(100);
            e.HasIndex(x => new { x.UserId, x.NotificationId }).IsUnique();
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WatchedMovie>(e =>
        {
            e.HasIndex(x => x.MovieId).IsUnique();
            e.HasIndex(x => new { x.Status, x.RequestedById });
            // Deleting the movie or the requester drops the question; whoever asked for a deletion is just forgotten.
            e.HasOne(x => x.Movie).WithMany().HasForeignKey(x => x.MovieId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.RequestedBy).WithMany().HasForeignKey(x => x.RequestedById).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(x => x.DeletionRequestedBy).WithMany().HasForeignKey(x => x.DeletionRequestedById).OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<PushSubscription>(e =>
        {
            e.Property(x => x.Endpoint).HasMaxLength(PushSubscriptionLimits.Endpoint);
            e.HasIndex(x => x.Endpoint).IsUnique();
            e.Property(x => x.P256dh).HasMaxLength(PushSubscriptionLimits.Key);
            e.Property(x => x.Auth).HasMaxLength(PushSubscriptionLimits.Key);
            e.Property(x => x.Name).HasMaxLength(PushSubscriptionLimits.Name);
            e.HasIndex(x => x.UserId);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<NotificationAgent>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(NotificationAgent.MaxNameLength);
            e.Property(x => x.Type).HasMaxLength(NotificationAgent.MaxTypeLength);
            HasPluginValues(e.Property(x => x.Settings));
        });

        modelBuilder.Entity<TranscodeJob>(e =>
        {
            e.Property(x => x.Title).HasMaxLength(TranscodeJob.MaxTitleLength);
            e.Property(x => x.SourcePath).HasMaxLength(TranscodeJob.MaxPathLength);
            e.Property(x => x.TempPath).HasMaxLength(TranscodeJob.MaxPathLength);
            e.Property(x => x.RuleName).HasMaxLength(TranscodeJob.MaxRuleLength);
            e.Property(x => x.SourceCodec).HasMaxLength(TranscodeJob.MaxCodecLength);
            e.Property(x => x.TargetCodec).HasMaxLength(TranscodeJob.MaxCodecLength);
            e.Property(x => x.Encoder).HasMaxLength(TranscodeJob.MaxEncoderLength);
            e.Property(x => x.Message).HasMaxLength(TranscodeJob.MaxMessageLength);
            e.Property(x => x.Options).HasMaxLength(TranscodeJob.MaxOptionsLength);
            // The queue is read in order of status, position then id; history newest first.
            e.HasIndex(x => new { x.Status, x.Position, x.Id });
            e.HasIndex(x => x.Finished);
            e.HasIndex(x => x.MovieFileId);
            e.HasIndex(x => x.EpisodeFileId);
            e.HasIndex(x => x.MovieId);
            e.HasIndex(x => x.SeriesId);
            // History outlives the file and the title: the links just go.
            e.HasOne<MovieFile>().WithMany().HasForeignKey(x => x.MovieFileId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<EpisodeFile>().WithMany().HasForeignKey(x => x.EpisodeFileId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<Movie>().WithMany().HasForeignKey(x => x.MovieId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<Series>().WithMany().HasForeignKey(x => x.SeriesId).OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<TranscodeStat>(e =>
        {
            e.Property(x => x.RuleName).HasMaxLength(TranscodeJob.MaxRuleLength);
            e.Property(x => x.SourceCodec).HasMaxLength(TranscodeJob.MaxCodecLength);
            e.Property(x => x.TargetCodec).HasMaxLength(TranscodeJob.MaxCodecLength);
            e.Property(x => x.Encoder).HasMaxLength(TranscodeJob.MaxEncoderLength);
            // Read by period; a finished job looks its row up by hour. No foreign key to the library: a deleted
            // library's figures stay, under its old id.
            e.HasIndex(x => x.Hour);
        });
    }

    /// <summary>Column lengths of the OMDb fields shared by movies and series.</summary>
    private static void ConfigureOmdb<T>(Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<T> e) where T : class, IOmdbFields
    {
        e.Property<string?>(nameof(IOmdbFields.RottenTomatoesUrl)).HasMaxLength(Krakarr.Core.Metadata.RatingsInfo.UrlMaxLength);
        e.Property<string?>(nameof(IOmdbFields.Certification)).HasMaxLength(Krakarr.Core.Metadata.RatingsInfo.RatedMaxLength);
        e.Property<string?>(nameof(IOmdbFields.Awards)).HasMaxLength(Krakarr.Core.Metadata.RatingsInfo.AwardsMaxLength);
        e.Property<string?>(nameof(IOmdbFields.BoxOffice)).HasMaxLength(Krakarr.Core.Metadata.RatingsInfo.BoxOfficeMaxLength);
        e.Property<string?>(nameof(IOmdbFields.Director)).HasMaxLength(Krakarr.Core.Metadata.RatingsInfo.PeopleMaxLength);
        e.Property<string?>(nameof(IOmdbFields.Writer)).HasMaxLength(Krakarr.Core.Metadata.RatingsInfo.PeopleMaxLength);
        e.Property<string?>(nameof(IOmdbFields.OmdbPlot)).HasMaxLength(Krakarr.Core.Metadata.RatingsInfo.PlotMaxLength);
    }
}
