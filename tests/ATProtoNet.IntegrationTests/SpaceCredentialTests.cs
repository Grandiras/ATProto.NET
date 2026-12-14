using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using ATProtoNet.Crypto;
using ATProtoNet.Http;
using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Serialization;
using ATProtoNet.Spaces;

namespace ATProtoNet.IntegrationTests;

/// <summary>
/// The credential exchange, against a live space host.
/// </summary>
/// <remarks>
/// The refusals matter as much as the acceptance: a credential is whole-space read access, so if the
/// exchange succeeded for the wrong reasons — a replayed token, a signature by someone else's key — the
/// positive tests would still pass.
/// </remarks>
[Collection("Spaces")]
public class SpaceCredentialTests(SpaceNetworkFixture fixture)
{
    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task GetDelegationTokenAsync_MintsATokenAddressedToTheSpaceAuthority()
    {
        var space = await fixture.CreateSpaceAsync("deleg-shape", members: [fixture.Member]);

        var response = await fixture.Member.Client.Space.GetDelegationTokenAsync(space);
        var token = SpaceTokens.Parse(SpaceTokenType.Delegation, response.Token);

        Assert.Equal(fixture.Member.Did, token.Issuer);
        Assert.Equal(space.Value, token.Subject);
        Assert.Equal($"{fixture.Authority.Did}#atproto_pds", token.Audience);
        Assert.Equal("#atproto", token.KeyId);
        Assert.False(string.IsNullOrEmpty(token.TokenId));
        Assert.Equal(TimeSpan.FromSeconds(60), token.ExpiresAt - token.IssuedAt);
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task GetDelegationTokenAsync_SignedInWithAnAppPassword_IsRefused()
    {
        var space = await fixture.CreateSpaceAsync("deleg-app-password", members: [fixture.Member]);
        var appPassword = await fixture.Member.Client.Server.CreateAppPasswordAsync($"spaces-{Guid.NewGuid():N}"[..20]);
        using var client = new AtProtoClient(new AtProtoClientOptions { InstanceUrl = fixture.PdsUrl, AutoRefreshSession = false });
        await client.LoginAsync(fixture.Member.Handle, appPassword.Password);

        await Assert.ThrowsAnyAsync<XrpcException>(() => client.Space.GetDelegationTokenAsync(space));
        await Assert.ThrowsAnyAsync<XrpcException>(() => client.Space.ListRecordsAsync(space, fixture.Member.Did));
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task GetCredentialAsync_ExchangesADelegationTokenForAKeyBoundCredential()
    {
        var space = await fixture.CreateSpaceAsync("cred-mint", members: [fixture.Member]);

        await using var provider = fixture.CreateProvider(fixture.Member);
        var credential = await provider.GetCredentialAsync(space);

        Assert.Equal(space, credential.Space);
        Assert.Equal(fixture.Authority.Did, credential.Token.Issuer);
        Assert.Equal(space.Value, credential.Token.Subject);
        Assert.Null(credential.Token.Audience);
        Assert.Equal(credential.Key.ToDidKey(), credential.Token.ConfirmationKeyId);
        Assert.False(string.IsNullOrEmpty(credential.Token.TokenId));
        Assert.InRange(credential.ExpiresAt - credential.Token.IssuedAt, TimeSpan.FromSeconds(1), TimeSpan.FromHours(1));
        Assert.False(credential.IsExpired());
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task GetCredentialAsync_ReportsTheSpacesRevision()
    {
        var space = await fixture.CreateSpaceAsync("cred-rev", members: [fixture.Member]);
        await using var provider = fixture.CreateProvider(fixture.Member);

        Assert.Null((await provider.GetCredentialAsync(space)).SpaceRev);

        await fixture.WriteAsync(fixture.Member, space, "the space's first update");
        var writer = Assert.Single(await fixture.ReadWritersAsync(space, writers => writers.Count == 1));

        Assert.Equal(writer.SpaceRev, (await provider.GetCredentialAsync(space, forceRenew: true)).SpaceRev);
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task GetCredentialAsync_CachesUntilForcedToRenew()
    {
        var space = await fixture.CreateSpaceAsync("cred-cache", members: [fixture.Member]);

        await using var provider = fixture.CreateProvider(fixture.Member);

        var first = await provider.GetCredentialAsync(space);
        Assert.Same(first, await provider.GetCredentialAsync(space));

        // A renewal is a second full exchange, with a fresh delegation token and a fresh key.
        var renewed = await provider.GetCredentialAsync(space, forceRenew: true);
        Assert.NotEqual(first.Raw, renewed.Raw);
        Assert.NotEqual(first.Token.ConfirmationKeyId, renewed.Token.ConfirmationKeyId);

        // A reader made with the first keeps working: renewing revokes nothing.
        await fixture.WriteAsync(fixture.Member, space, "still readable");
        using var response = await GetLatestCommitAsync(space, first, first.Key);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task CreateReaderForRepoAsync_ReadsAnotherMembersRepo()
    {
        var space = await fixture.CreateSpaceAsync("cred-read", members: [fixture.Member]);
        var written = await fixture.WriteAsync(fixture.Member, space, "members only", rkey: "shared");

        await using var provider = fixture.CreateProvider(fixture.Authority);
        using var reader = await provider.CreateReaderForRepoAsync(space, fixture.Member.Did);

        Assert.Equal(fixture.PdsUrl, reader.HostUrl);

        var record = await reader.Space.GetRecordAsync(written.Uri);
        Assert.Equal("members only", record.Value.GetProperty("text").GetString());
        Assert.Equal(written.Cid, record.Cid);

        // Several requests on one credential and one audience.
        Assert.Single((await reader.Space.ListRecordsAsync(space, fixture.Member.Did)).Records);
        Assert.Equal(space, (await reader.Space.GetLatestCommitAsync(space, fixture.Member.Did)).Commit.Space);
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task AuthorizeSpaceSync_RefusesAReplayedDelegationToken()
    {
        var space = await fixture.CreateSpaceAsync("deleg-replay", members: [fixture.Member]);
        var delegation = await fixture.Member.Client.Space.GetDelegationTokenAsync(space);

        // A fresh key each time, so it is the token's single use that refuses the second exchange.
        using var first = await ExchangeAsync(space, delegation.Token);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        using var replayed = await ExchangeAsync(space, delegation.Token);
        Assert.False(replayed.IsSuccessStatusCode);
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task AuthorizeSpaceSync_RefusesADelegationTokenForAnotherSpace()
    {
        var space = await fixture.CreateSpaceAsync("deleg-sub", members: [fixture.Member]);
        var other = await fixture.CreateSpaceAsync("deleg-sub-other", members: [fixture.Member]);

        var delegation = await fixture.Member.Client.Space.GetDelegationTokenAsync(space);

        using var response = await ExchangeAsync(other, delegation.Token);
        Assert.Equal(SpaceErrors.InvalidDelegationToken, await ErrorOf(response));
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task AuthorizeSpaceSync_RefusesToBindACredentialToAKeyThatIsNotP256()
    {
        var space = await fixture.CreateSpaceAsync("cred-k256", members: [fixture.Member]);
        var delegation = await fixture.Member.Client.Space.GetDelegationTokenAsync(space);
        using var key = AtProtoCrypto.GenerateK256Key();

        using var response = await ExchangeAsync(space, delegation.Token, key.ToDidKey());

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task SpaceCredential_SignedByAnotherKey_IsRefused()
    {
        var space = await fixture.CreateSpaceAsync("cred-rebind", members: [fixture.Member]);
        await fixture.WriteAsync(fixture.Member, space, "not yours to read");

        await using var provider = fixture.CreateProvider(fixture.Authority);
        var credential = await provider.GetCredentialAsync(space);

        // Whoever the credential is presented to could otherwise present it elsewhere.
        using var attacker = AtProtoCrypto.GenerateP256Key();
        using var response = await GetLatestCommitAsync(space, credential, attacker);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(SpaceErrors.BadSpaceSignature, await ErrorOf(response));
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task SpaceCredential_SignedForAnotherAudience_IsRefused()
    {
        var space = await fixture.CreateSpaceAsync("cred-aud", members: [fixture.Member]);
        await fixture.WriteAsync(fixture.Member, space, "member repo");

        await using var provider = fixture.CreateProvider(fixture.Authority);
        var credential = await provider.GetCredentialAsync(space);

        // A repo operation signed for anyone but the repo's owner, even by the right key on the right host.
        using var response = await GetLatestCommitAsync(space, credential, credential.Key, audience: fixture.Authority.Did);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(SpaceErrors.BadSpaceAudience, await ErrorOf(response));
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task SpaceCredential_PresentedAsABearerToken_IsRefused()
    {
        var space = await fixture.CreateSpaceAsync("cred-bearer", members: [fixture.Member]);
        await fixture.WriteAsync(fixture.Member, space, "bearer bait");

        await using var provider = fixture.CreateProvider(fixture.Authority);
        var credential = await provider.GetCredentialAsync(space);

        using var client = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, LatestCommitUri(space, fixture.Member.Did));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential.Raw);

        using var response = await client.SendAsync(request);
        Assert.False(response.IsSuccessStatusCode);

        // The control: the same credential, presented under its own scheme with a signature.
        using var proper = await GetLatestCommitAsync(space, credential, credential.Key);
        Assert.Equal(HttpStatusCode.OK, proper.StatusCode);
    }

    [RequiresFact(IntegrationRequirement.Spaces)]
    public async Task SpaceCredential_ForAnotherSpace_IsRefused()
    {
        var space = await fixture.CreateSpaceAsync("cred-scope", members: [fixture.Member]);
        var other = await fixture.CreateSpaceAsync("cred-scope-other", members: [fixture.Member]);
        await fixture.WriteAsync(fixture.Member, other, "another perimeter");

        await using var provider = fixture.CreateProvider(fixture.Member);
        using var reader = await provider.CreateReaderForRepoAsync(space, fixture.Member.Did);

        var refusal = await Assert.ThrowsAnyAsync<XrpcException>(
            () => reader.Space.GetLatestCommitAsync(other, fixture.Member.Did));
        Assert.True((int)refusal.StatusCode is >= 400 and < 500);
    }

    /// <summary>One <c>authorizeSpaceSync</c> call by hand, so that a test can vary one half of it.</summary>
    private async Task<HttpResponseMessage> ExchangeAsync(SpaceUri space, string delegationToken, string? credentialKey = null)
    {
        using var key = AtProtoCrypto.GenerateP256Key();
        using var client = new HttpClient();
        return await client.PostAsJsonAsync(
            $"{fixture.PdsUrl}/xrpc/com.atproto.space.authorizeSpaceSync",
            new AuthorizeSpaceSyncRequest
            {
                Space = space,
                CredentialKey = credentialKey ?? key.ToDidKey(),
                DelegationToken = delegationToken,
            },
            AtProtoJsonDefaults.Options);
    }

    // Reads the member's latest commit with the credential, signed by signer for audience.
    private async Task<HttpResponseMessage> GetLatestCommitAsync(
        SpaceUri space, SpaceCredential credential, AtProtoKey signer, Did? audience = null)
    {
        audience ??= fixture.Member.Did;
        var authorization = $"{SpaceHttpSignature.CredentialScheme} {credential.Raw}";
        var signature = SpaceHttpSignature.SignRequest(signer, authorization, audience);
        using var keyShare = AtProtoCrypto.GenerateP256Key();

        using var client = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, LatestCommitUri(space, fixture.Member.Did));
        request.Headers.TryAddWithoutValidation("Authorization", authorization);
        request.Headers.TryAddWithoutValidation(SpaceHttpSignature.AudienceHeader, audience.Value);
        request.Headers.TryAddWithoutValidation("Signature-Input", signature.SignatureInput);
        request.Headers.TryAddWithoutValidation("Signature", signature.Signature);
        request.Headers.TryAddWithoutValidation(
            "Accept-Signature",
            $"mac=(\"atproto-space-commit\";sf);keyid=\"{keyShare.ToDidKey()}\";tag=\"atproto-space-commit\"");

        return await client.SendAsync(request);
    }

    private string LatestCommitUri(SpaceUri space, Did repo) =>
        $"{fixture.PdsUrl}/xrpc/com.atproto.space.getLatestCommit?space={Uri.EscapeDataString(space.Value)}&repo={repo}";

    private static async Task<string?> ErrorOf(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<XrpcError>())?.Error;

    private sealed record XrpcError(string? Error, string? Message);
}
