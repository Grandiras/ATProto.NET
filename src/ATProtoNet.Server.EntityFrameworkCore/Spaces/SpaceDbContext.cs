using Microsoft.EntityFrameworkCore;

namespace ATProtoNet.Server.EntityFrameworkCore;

/// <summary>
/// DbContext for the space server's durable state: the authority's writer set and notification
/// registrations, the configured spaces and their member lists, and the
/// single-use-token replay table.
/// </summary>
/// <remarks>
/// <para>Use this context as-is, or add the entities to a context you already have by calling
/// <see cref="ConfigureSpaceModel(ModelBuilder)"/> — or the narrower
/// <see cref="ConfigureSpaceAuthorityModel"/>, <see cref="ConfigureSpaceManagementModel"/>,
/// <see cref="ConfigureSpaceCredentialRevocationModel"/> and
/// <see cref="JtiReplayDbContext.ConfigureJtiReplayModel"/> — from your own
/// <c>OnModelCreating</c>. A service that is an authority but not a repo host, or that keeps its
/// replay entries elsewhere, only needs the parts it registers.</para>
/// <para>The string columns are sized for real-world DIDs, NSIDs, and record keys rather than
/// for the protocol's theoretical maxima, because they are index keys: a provider with a tight
/// index-key limit (SQL Server's 900 bytes) rejects wider ones. Narrow or widen them from your
/// own <c>OnModelCreating</c> after calling the configuration methods if your deployment needs
/// something else.</para>
/// </remarks>
public class SpaceDbContext : DbContext
{
    /// <summary>The spaces this authority gates.</summary>
    public DbSet<SpaceEntity> AtProtoSpaces => Set<SpaceEntity>();

    /// <summary>The writer sets of the spaces this authority gates.</summary>
    public DbSet<SpaceWriterEntity> AtProtoSpaceWriters => Set<SpaceWriterEntity>();

    /// <summary>The syncers registered for notifications.</summary>
    public DbSet<SpaceNotifyRegistrationEntity> AtProtoSpaceNotifyRegistrations => Set<SpaceNotifyRegistrationEntity>();

    /// <summary>The spaces as their authority configured them.</summary>
    public DbSet<SpaceConfigurationEntity> AtProtoSpaceConfigurations => Set<SpaceConfigurationEntity>();

    /// <summary>The member lists of the memberspaces.</summary>
    public DbSet<SpaceMemberEntity> AtProtoSpaceMembers => Set<SpaceMemberEntity>();

    /// <summary>
    /// The single-use token identifiers already spent, for
    /// <see cref="EfCoreJtiReplayStore{TContext}"/>.
    /// </summary>
    public DbSet<JtiReplayEntity> AtProtoJtiReplay => Set<JtiReplayEntity>();

    /// <summary>The space credentials revoked by their authority, for <see cref="EfCoreSpaceCredentialRevocationStore{TContext}"/>.</summary>
    public DbSet<SpaceCredentialRevocationEntity> AtProtoSpaceCredentialRevocations => Set<SpaceCredentialRevocationEntity>();

    /// <summary>Creates a new <see cref="SpaceDbContext"/>.</summary>
    /// <param name="options">The context options.</param>
    public SpaceDbContext(DbContextOptions<SpaceDbContext> options) : base(options)
    {
    }

    /// <summary>Creates a new instance with generic options (for derived contexts).</summary>
    /// <param name="options">The context options.</param>
    protected SpaceDbContext(DbContextOptions options) : base(options)
    {
    }

    /// <inheritdoc/>
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ConfigureSpaceModel(modelBuilder);
    }

    /// <summary>
    /// Applies every space entity configuration: the authority's, the space management's, and the
    /// replay table's.
    /// </summary>
    public static void ConfigureSpaceModel(ModelBuilder modelBuilder)
    {
        ConfigureSpaceAuthorityModel(modelBuilder);
        ConfigureSpaceManagementModel(modelBuilder);
        ConfigureSpaceCredentialRevocationModel(modelBuilder);
        JtiReplayDbContext.ConfigureJtiReplayModel(modelBuilder);
    }

    /// <summary>
    /// Applies the configuration <see cref="EfCoreSpaceAuthorityStore{TContext}"/> needs: the
    /// spaces, their writer sets, and their notification registrations.
    /// </summary>
    public static void ConfigureSpaceAuthorityModel(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.Entity<SpaceEntity>(entity =>
        {
            entity.ToTable("AtProtoSpaces");
            entity.HasKey(e => e.Space);
            entity.Property(e => e.Space).HasMaxLength(512);
            entity.Property(e => e.Deleted);
            entity.Property(e => e.LastSpaceRev).HasMaxLength(64);
        });

        modelBuilder.Entity<SpaceWriterEntity>(entity =>
        {
            entity.ToTable("AtProtoSpaceWriters");
            entity.HasKey(e => new { e.Space, e.Did });
            entity.Property(e => e.Space).HasMaxLength(512);
            entity.Property(e => e.Did).HasMaxLength(512);
            entity.Property(e => e.RepoRev).HasMaxLength(64).IsRequired();
            entity.Property(e => e.SpaceRev).HasMaxLength(64).IsRequired();
            entity.Property(e => e.Data).IsRequired();

            // listWriters pages by space revision, and a revision is assigned once.
            entity.HasIndex(e => new { e.Space, e.SpaceRev }).IsUnique();
        });

        modelBuilder.Entity<SpaceNotifyRegistrationEntity>(entity =>
        {
            entity.ToTable("AtProtoSpaceNotifyRegistrations");
            entity.HasKey(e => new { e.Space, e.Id });
            entity.Property(e => e.Space).HasMaxLength(512);
            entity.Property(e => e.Id).HasMaxLength(64);
            entity.Property(e => e.Endpoint).IsRequired();
            entity.Property(e => e.Token).HasMaxLength(512).IsRequired();

            // Stored as Unix milliseconds. A DateTimeOffset column is compared differently by
            // every provider, and a registration is only touched if it still lapses when it did.
            entity.Property(e => e.ExpiresAt).HasConversion(
                value => value.ToUnixTimeMilliseconds(),
                value => DateTimeOffset.FromUnixTimeMilliseconds(value));
        });
    }

    /// <summary>
    /// Applies the configuration <see cref="EfCoreSpaceManagementStore{TContext}"/> needs: the
    /// spaces and their member lists.
    /// </summary>
    public static void ConfigureSpaceManagementModel(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.Entity<SpaceConfigurationEntity>(entity =>
        {
            entity.ToTable("AtProtoSpaceConfigurations");
            entity.HasKey(e => e.Space);
            entity.Property(e => e.Space).HasMaxLength(512);
            entity.Property(e => e.Policy).IsRequired();
        });

        modelBuilder.Entity<SpaceMemberEntity>(entity =>
        {
            entity.ToTable("AtProtoSpaceMembers");
            entity.HasKey(e => new { e.Space, e.Did });
            entity.Property(e => e.Space).HasMaxLength(512);
            entity.Property(e => e.Did).HasMaxLength(512);
        });
    }

    /// <summary>
    /// Applies the configuration <see cref="EfCoreSpaceCredentialRevocationStore{TContext}"/> needs:
    /// the revoked credentials.
    /// </summary>
    public static void ConfigureSpaceCredentialRevocationModel(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.Entity<SpaceCredentialRevocationEntity>(entity =>
        {
            entity.ToTable("AtProtoSpaceCredentialRevocations");
            entity.HasKey(e => new { e.Space, e.CredentialId });
            entity.Property(e => e.Space).HasMaxLength(512);
            entity.Property(e => e.CredentialId).HasMaxLength(255);

            // The sweep deletes by retention across every space, so it needs its own index.
            entity.HasIndex(e => e.RetainUntil);
        });
    }
}
