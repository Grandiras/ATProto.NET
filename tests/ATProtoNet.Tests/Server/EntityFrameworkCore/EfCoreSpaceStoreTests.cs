using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Server.EntityFrameworkCore;
using ATProtoNet.Server.Spaces;
using ATProtoNet.Spaces;
using ATProtoNet.Tests.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace ATProtoNet.Tests.Server.EntityFrameworkCore;

/// <summary>A SQLite database in memory, reached over a connection of its own by every context, as instances of one service reach theirs.</summary>
internal sealed class SpaceDatabase : IDbContextFactory<SpaceDbContext>, IDisposable
{
    private readonly SqliteConnection _keepAlive = new($"Data Source=spaces-{Guid.NewGuid():N};Mode=Memory;Cache=Shared");
    private readonly DbContextOptions<SpaceDbContext> _options;

    public SpaceDatabase()
    {
        // The database lives for as long as one connection to it is open.
        _keepAlive.Open();
        _options = new DbContextOptionsBuilder<SpaceDbContext>().UseSqlite(_keepAlive.ConnectionString).Options;
        using var context = CreateDbContext();
        context.Database.EnsureCreated();
    }

    public SpaceDbContext CreateDbContext() => new(_options);

    public void Dispose() => _keepAlive.Dispose();
}

/// <summary>The contract every <see cref="ISpaceAuthorityStore"/> must satisfy, over SQLite.</summary>
public sealed class EfCoreSpaceAuthorityStoreTests : SpaceAuthorityStoreContractTests, IDisposable
{
    private readonly SpaceDatabase _database = new();

    public void Dispose() => _database.Dispose();

    protected override ISpaceAuthorityStore CreateStore() => new EfCoreSpaceAuthorityStore<SpaceDbContext>(_database);

    protected override Task DeclareSpaceAsync(ISpaceAuthorityStore store, SpaceUri space) =>
        ((EfCoreSpaceAuthorityStore<SpaceDbContext>)store).DeclareSpaceAsync(space);

    protected override Task MarkDeletedAsync(ISpaceAuthorityStore store, SpaceUri space) =>
        ((EfCoreSpaceAuthorityStore<SpaceDbContext>)store).MarkDeletedAsync(space);

    [Fact]
    public async Task State_SurvivesTheStoreItWasWrittenThrough()
    {
        // The point of the whole exercise: state outlives the process that recorded it, and a
        // second instance reading the same database sees it.
        var alice = Did.Parse("did:plc:alice");
        var syncer = new SpaceNotifyEndpoint("https://syncer.example.com", "token");
        var written = await CreateStore().RecordWriteAsync(Space, alice, Tid.Parse("3kaaaaaaaaaaa"), [7]);
        await CreateStore().PutRegistrationAsync(Space, syncer, DateTimeOffset.UnixEpoch);

        Assert.Equal(alice, Assert.IsType<SpaceRepoWrite>(Assert.Single((await CreateStore().ListWritersAsync(Space, 10, null)).Repos)).Repo);
        Assert.Equal(written!.SpaceRev, await CreateStore().GetSpaceRevAsync(Space));
        Assert.Equal(syncer, Assert.Single(await CreateStore().ListRegistrationsAsync(Space)).Endpoint);
    }

    [Fact]
    public async Task RecordWriteAsync_UnderACollationThatIsNotOrdinal_StillOrdersRevisionsByTheirBytes()
    {
        // A SQL comparison follows the column's collation, and a TID's order is its bytes' only
        // under some (Danish sorts "aa" after "z"). A reversed collation is the extreme case.
        await using var connection = new SqliteConnection($"Data Source=collated-{Guid.NewGuid():N};Mode=Memory;Cache=Shared");
        await connection.OpenAsync();
        connection.CreateCollation("REVERSED", (x, y) => -string.CompareOrdinal(x, y));
        var options = new DbContextOptionsBuilder<ReversedRevisionContext>().UseSqlite(connection).Options;
        await using (var context = new ReversedRevisionContext(options))
            await context.Database.EnsureCreatedAsync();

        var store = new EfCoreSpaceAuthorityStore<ReversedRevisionContext>(new ReversedRevisionFactory(options));
        var alice = Did.Parse("did:plc:alice");

        Assert.NotNull(await store.RecordWriteAsync(Space, alice, Tid.Parse("3kbbbbbbbbbbb"), [2]));
        Assert.Null(await store.RecordWriteAsync(Space, alice, Tid.Parse("3kaaaaaaaaaaa"), [1]));
        Assert.NotNull(await store.RecordWriteAsync(Space, alice, Tid.Parse("3kccccccccccc"), [3]));
    }

    /// <summary>The authority model with its revision column under a collation that reverses the byte order.</summary>
    private sealed class ReversedRevisionContext(DbContextOptions<ReversedRevisionContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            SpaceDbContext.ConfigureSpaceAuthorityModel(modelBuilder);
            modelBuilder.Entity<SpaceWriterEntity>().Property(e => e.RepoRev).UseCollation("REVERSED");
        }
    }

    private sealed class ReversedRevisionFactory(DbContextOptions<ReversedRevisionContext> options)
        : IDbContextFactory<ReversedRevisionContext>
    {
        public ReversedRevisionContext CreateDbContext() => new(options);
    }
}

/// <summary>The contract every <see cref="ISpaceManagementStore"/> must satisfy, over SQLite.</summary>
public sealed class EfCoreSpaceManagementStoreTests : SpaceManagementStoreContractTests, IDisposable
{
    private readonly SpaceDatabase _database = new();

    public void Dispose() => _database.Dispose();

    protected override ISpaceManagementStore CreateStore() => new EfCoreSpaceManagementStore<SpaceDbContext>(_database);

    [Fact]
    public async Task MemberList_SurvivesTheStoreItWasWrittenThrough()
    {
        // A member list is never published to the network, so a restart that loses it loses the
        // space's access control with nothing to rebuild it from.
        var alice = Did.Parse("did:plc:alice");
        await CreateStore().CreateSpaceAsync(Space, new MemberspacePolicy());
        await CreateStore().PutMembersAsync(Space, [Member(alice, read: true, write: false)]);

        var member = await CreateStore().GetMemberAsync(Space, alice);

        Assert.Equal((true, false), (member!.Read, member.Write));
    }
}
