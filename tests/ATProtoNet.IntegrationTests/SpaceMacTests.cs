using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ATProtoNet.Crypto;
using ATProtoNet.Identity;
using ATProtoNet.Spaces;

namespace ATProtoNet.IntegrationTests;

/// <summary>
/// The MAC a repo host puts on what it serves, and what a <see cref="SpaceReader"/> does when it does not
/// verify. The responses are a live host's, altered on their way back.
/// </summary>
[Collection("Spaces")]
public class SpaceMacTests(SpaceNetworkFixture fixture)
{
    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task AnAccount_PublishesAKemKey()
    {
        var document = await fixture.DidResolver.ResolveAsync(fixture.Member.Did);

        Assert.Equal(DidDocumentEntryStatus.Found, document.TryGetVerificationKey(SpaceAuthority.KemKeyId, out var key));
        Assert.StartsWith("did:key:zDn", key);
        Assert.NotEqual(document.GetSigningKey(), key);
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task ASyncer_RefusesACommitThatWasAltered()
    {
        var space = await fixture.CreateSpaceAsync("mac-commit", members: [fixture.Member]);
        await fixture.WriteAsync(fixture.Member, space, "one");
        var honest = await ReadAsync(space, alter: null, r => r.Space.GetLatestCommitAsync(space, fixture.Member.Did));
        var other = await fixture.WriteAsync(fixture.Member, space, "two");
        Assert.NotNull(other);

        // The whole commit replaced, in the body and in the header its MAC covers.
        var data = Convert.ToBase64String(honest.Commit.Data).TrimEnd('=');
        await Assert.ThrowsAsync<SpaceRepoVerificationException>(() => ReadAsync(
            space,
            response => Replace(response, honest.Commit.Rev.Value, data),
            r => r.Space.GetLatestCommitAsync(space, fixture.Member.Did)));

        // Only the body.
        await Assert.ThrowsAsync<SpaceRepoVerificationException>(() => ReadAsync(
            space,
            response => AlterBodyAsync(response, body => body.Replace("\"rev\":\"3", "\"rev\":\"2")),
            r => r.Space.GetLatestCommitAsync(space, fixture.Member.Did)));

        static async Task Replace(HttpResponseMessage response, string rev, string data)
        {
            var header = Assert.Single(response.Headers.GetValues("Atproto-Space-Commit"));
            response.Headers.Remove("Atproto-Space-Commit");
            response.Headers.TryAddWithoutValidation("Atproto-Space-Commit", Regex.Replace(
                header, "rev=\"[^\"]*\", data=:[^:]*:", $"rev=\"{rev}\", data=:{data}=:"));
            await AlterBodyAsync(response, body => Regex.Replace(
                Regex.Replace(body, "\"rev\":\"[^\"]*\"", $"\"rev\":\"{rev}\""),
                "\"\\$bytes\":\"[^\"]*\"", $"\"$bytes\":\"{data}\""));
        }
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task ASyncer_RefusesARecordThatWasAltered()
    {
        var space = await fixture.CreateSpaceAsync("mac-record", members: [fixture.Member]);
        var record = await fixture.WriteAsync(fixture.Member, space, "pay alice");

        await Assert.ThrowsAsync<SpaceRepoVerificationException>(() => ReadAsync(
            space,
            response => AlterBodyAsync(response, body => body.Replace("pay alice", "pay mallory")),
            r => r.Space.GetRecordAsync(record.Uri)));
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task ASyncer_RefusesARepoWhoseRecordsWereAltered()
    {
        var space = await fixture.CreateSpaceAsync("mac-repo", members: [fixture.Member]);
        await fixture.WriteAsync(fixture.Member, space, "pay alice");

        await Assert.ThrowsAsync<SpaceRepoVerificationException>(() => ReadAsync(
            space,
            response => AlterBodyAsync(response, body => body.Replace("pay alice", "pay mally")),
            async r =>
            {
                await using var download = await r.Space.GetRepoAsync(space, fixture.Member.Did);
                return await download.ReadAsync();
            }));
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task ASyncer_RefusesAResponseWithoutAMac()
    {
        var space = await fixture.CreateSpaceAsync("mac-missing", members: [fixture.Member]);
        await fixture.WriteAsync(fixture.Member, space, "unauthenticated");

        await Assert.ThrowsAsync<SpaceRepoVerificationException>(() => ReadAsync(
            space,
            response =>
            {
                response.Headers.Remove("Signature");
                return Task.CompletedTask;
            },
            r => r.Space.GetLatestCommitAsync(space, fixture.Member.Did)));
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task ASyncer_RefreshesTheAuthorsKeyOnceBeforeGivingUp()
    {
        var space = await fixture.CreateSpaceAsync("mac-rotated", members: [fixture.Member]);
        await fixture.WriteAsync(fixture.Member, space, "under a new key");

        // The syncer's cached document still has the key the account had before it rotated.
        var stale = new StaleKeyResolver(fixture.DidResolver, fixture.Member.Did, refreshHelps: true);
        await using var provider = fixture.CreateProvider(fixture.Authority, didResolver: stale);
        using var reader = await provider.CreateReaderForRepoAsync(space, fixture.Member.Did);
        Assert.NotNull((await reader.Space.GetLatestCommitAsync(space, fixture.Member.Did)).Commit);
        Assert.Equal(1, stale.Refreshes);

        // A host that does not hold the author's key at all.
        var wrong = new StaleKeyResolver(fixture.DidResolver, fixture.Member.Did, refreshHelps: false);
        await using var other = fixture.CreateProvider(fixture.Authority, didResolver: wrong);
        using var refused = await other.CreateReaderForRepoAsync(space, fixture.Member.Did);
        await Assert.ThrowsAsync<SpaceRepoVerificationException>(() => refused.Space.GetLatestCommitAsync(space, fixture.Member.Did));
        Assert.Equal(1, wrong.Refreshes);
    }

    // Reads the member's repo as the authority, with every read answered by the live host and then altered.
    private async Task<T> ReadAsync<T>(SpaceUri space, Func<HttpResponseMessage, Task>? alter, Func<SpaceReader, Task<T>> read)
    {
        using var http = new HttpClient(new AlteringHandler(alter));
        await using var provider = fixture.CreateProvider(fixture.Authority, httpClient: http);
        using var reader = await provider.CreateReaderForRepoAsync(space, fixture.Member.Did);
        return await read(reader);
    }

    // Latin-1 keeps every byte of a binary body as it is.
    private static async Task AlterBodyAsync(HttpResponseMessage response, Func<string, string> alter)
    {
        var before = Encoding.Latin1.GetString(await response.Content.ReadAsByteArrayAsync());
        var after = alter(before);
        Assert.NotEqual(before, after);

        var content = new ByteArrayContent(Encoding.Latin1.GetBytes(after));
        content.Headers.ContentType = response.Content.Headers.ContentType;
        response.Content = content;
    }

    private sealed class AlteringHandler(Func<HttpResponseMessage, Task>? alter) : DelegatingHandler(new HttpClientHandler())
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            if (alter is not null && request.Method == HttpMethod.Get)
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                await alter(response);
            }

            return response;
        }
    }

    private sealed class StaleKeyResolver(IDidResolver inner, Did account, bool refreshHelps) : IDidResolver
    {
        private readonly string _staleKey = AtProtoCrypto.GenerateP256Key().ToDidKey();

        public int Refreshes { get; private set; }

        public Task<DidDocument> ResolveAsync(Did did, CancellationToken cancellationToken = default) =>
            ResolveAsync(did, stale: did == account, cancellationToken);

        public Task<DidDocument> RefreshAsync(Did did, CancellationToken cancellationToken = default)
        {
            Refreshes++;
            return ResolveAsync(did, stale: did == account && !refreshHelps, cancellationToken);
        }

        private async Task<DidDocument> ResolveAsync(Did did, bool stale, CancellationToken cancellationToken)
        {
            var document = await inner.ResolveAsync(did, cancellationToken);
            if (!stale)
                return document;

            var json = JsonSerializer.SerializeToNode(document)!;
            var method = json["verificationMethod"]!.AsArray()
                .Single(entry => entry!["id"]!.GetValue<string>().EndsWith(SpaceAuthority.KemKeyId, StringComparison.Ordinal))!;
            method["type"] = "Multikey";
            method["publicKeyMultibase"] = _staleKey["did:key:".Length..];
            return json.Deserialize<DidDocument>()!;
        }
    }
}
