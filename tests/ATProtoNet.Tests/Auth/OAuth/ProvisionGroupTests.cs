using System.Net;
using System.Text.Json;
using ATProtoNet.Auth;
using ATProtoNet.Auth.OAuth;
using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Org.Atgrp;
using Microsoft.Extensions.Logging.Abstractions;
using static ATProtoNet.Tests.Auth.SessionKit;

namespace ATProtoNet.Tests.Auth.OAuth;

/// <summary>
/// <see cref="OAuthClient.ProvisionGroupAsync"/>: an app starts a group on a group host and gets an
/// OAuth session as the group in the same call. The stub stands in for the host, which is the
/// group's PDS (here Alice's, so the group is <see cref="SessionKit.Alice"/>) and serves the
/// authorization server metadata; the shape follows the group host 0.15.0 Lexicon and a local run.
/// And the per-authorization <see cref="OAuthAuthorizationOptions.Scope"/> an app signs a person in
/// with for the group's own permissions.
/// </summary>
public sealed class ProvisionGroupTests : IDisposable
{
    private const string Endpoint = "/xrpc/org.atgrp.internal.provisionGroup";
    private const string ServiceAuth = "founder-service-auth";
    private const string GroupScope = "atproto include:org.atgrp.authManageMembers";

    private static readonly ProvisionGroupRequest Request = new()
    {
        Handle = Handle.Parse("hikers.pds.example.com"),
        DisplayName = "Hikers",
        Description = "Walks on Sundays",
        JoinPolicy = GroupJoinPolicy.Approval,
        Stewards = [Did.Parse("did:plc:carolcccccccccccccccccccc")],
        Scope = GroupScope,
    };

    private readonly StubServer _server = new();
    private readonly HttpClient _http;
    private readonly List<IDisposable> _owned = [];

    public ProvisionGroupTests() => _http = new HttpClient(_server);

    public void Dispose()
    {
        foreach (var owned in _owned)
            owned.Dispose();
        _http.Dispose();
        _server.Dispose();
    }

    private OAuthClient Client()
    {
        var client = OAuthClient(_http);
        _owned.Add(client);
        return client;
    }

    private static HttpResponseMessage Provisioned(
        string sub = "did:plc:alice", string scope = GroupScope, string meta = "at:space/did:plc:alice/org.atgrp.meta/self") => JsonResponse($$"""
        {"did":"did:plc:alice",
         "meta":"{{meta}}",
         "members":"at:space/did:plc:alice/org.atgrp.members/self",
         "session":{"access_token":"group-at","token_type":"DPoP","refresh_token":"group-rt","expires_in":900,
                    "scope":"{{scope}}","sub":"{{sub}}"} }
        """);

    private HttpResponseMessage Host(StubRequest request, Func<StubRequest, HttpResponseMessage>? provision = null) => request.Path switch
    {
        Endpoint => (provision ?? (_ => Provisioned()))(request),
        _ => AuthorizationServer(request),
    };

    [Fact]
    public async Task Provision_SendsTheFoundersServiceAuthAndTheClient_AndReturnsASessionAsTheGroup()
    {
        _server.Respond = r => Host(r);

        var group = await Client().ProvisionGroupAsync(Pds, ServiceAuth, Request);

        var sent = Assert.Single(_server.To(Endpoint));
        Assert.Equal("POST", sent.Method);
        Assert.Equal($"Bearer {ServiceAuth}", sent.Authorization);
        Assert.Equal("POST", sent.DPoPClaims.GetProperty("htm").GetString());
        Assert.Equal($"https://pds.example.com{Endpoint}", sent.DPoPClaims.GetProperty("htu").GetString());
        Assert.True(JsonElement.DeepEquals(
            JsonDocument.Parse($$"""
                {"handle":"hikers.pds.example.com","displayName":"Hikers","description":"Walks on Sundays","joinPolicy":"approval",
                 "stewards":[{"did":"did:plc:carolcccccccccccccccccccc"}],"scope":"{{GroupScope}}","clientId":"{{ClientId}}"}
                """).RootElement,
            JsonDocument.Parse(sent.Body!).RootElement), sent.Body);

        Assert.Equal(Alice, group.Did);
        Assert.Equal("at:space/did:plc:alice/org.atgrp.meta/self", group.Meta.Value);
        Assert.Equal(AtmosphereGroupSpaces.Members(Alice), group.Members);

        var session = group.Session;
        Assert.Equal(Alice, session.Did);
        Assert.Equal(AliceHandle, session.Handle);
        Assert.Equal(Pds, session.ServiceEndpoint);
        Assert.Equal("group-at", session.AccessToken);
        Assert.Equal("group-rt", session.RefreshToken);
        Assert.Equal(GroupScope, session.Scope);
        Assert.Equal(Issuer, session.Issuer);
        Assert.Equal(TokenEndpoint, session.TokenEndpoint);
        Assert.Equal(RevocationEndpoint, session.RevocationEndpoint);
        Assert.False(session.DPoPKey.IsEmpty);
        Assert.InRange(session.ExpiresAt!.Value, DateTimeOffset.UtcNow.AddSeconds(800), DateTimeOffset.UtcNow.AddSeconds(901));

        // The session keeps the DPoP key the host bound the tokens to: the one that signed the request.
        using var dpop = new DPoPProofGenerator(session.DPoPKey.ToArray());
        Assert.True(Jwt.TryDecode(sent.DPoP!, out var sentProof, out _));
        Assert.True(Jwt.TryDecode(dpop.GenerateProof("GET", "https://pds.example.com/"), out var keptProof, out _));
        Assert.True(JsonElement.DeepEquals(sentProof.Header.GetProperty("jwk"), keptProof.Header.GetProperty("jwk")));
    }

    [Fact]
    public async Task Provision_WithoutAScope_AsksForTheClientsOwn()
    {
        _server.Respond = r => Host(r, _ => Provisioned(scope: "atproto transition:generic"));

        await Client().ProvisionGroupAsync(Pds, ServiceAuth, new ProvisionGroupRequest { Handle = Request.Handle, DisplayName = "Hikers" });

        var body = JsonDocument.Parse(Assert.Single(_server.To(Endpoint)).Body!).RootElement;
        Assert.Equal(AtProtoScopes.Default, body.GetProperty("scope").GetString());
        Assert.False(body.TryGetProperty("stewards", out _));
        Assert.False(body.TryGetProperty("clientAssertion", out _));
    }

    [Fact]
    public async Task Provision_RetriesOnce_WithTheNonceTheHostAsksFor()
    {
        var calls = 0;
        _server.Respond = r => Host(r, _ =>
        {
            if (Interlocked.Increment(ref calls) > 1)
                return Provisioned();

            var challenge = OAuthError("use_dpop_nonce", HttpStatusCode.Unauthorized);
            challenge.Headers.TryAddWithoutValidation("DPoP-Nonce", "n-1");
            return challenge;
        });

        await Client().ProvisionGroupAsync(Pds, ServiceAuth, Request);

        var attempts = _server.To(Endpoint);
        Assert.Equal(2, attempts.Count);
        Assert.False(attempts[0].DPoPClaims.TryGetProperty("nonce", out _));
        Assert.Equal("n-1", attempts[1].DPoPClaims.GetProperty("nonce").GetString());
    }

    [Theory]
    [InlineData("NotAllowed", "the founder may not start groups here")]
    [InlineData("HandleTaken", "the handle is taken")]
    [InlineData("UntrustedApp", "PROVISIONING_CLIENTS does not list the app")]
    public async Task Provision_HostRefusal_SurfacesByItsName(string error, string message)
    {
        _server.Respond = r => Host(r, _ => JsonResponse($$"""{"error":"{{error}}","message":"{{message}}"}""", HttpStatusCode.BadRequest));

        var thrown = await Assert.ThrowsAsync<OAuthException>(() => Client().ProvisionGroupAsync(Pds, ServiceAuth, Request));

        Assert.Equal(error, thrown.Error);
        Assert.Contains(message, thrown.Message, StringComparison.Ordinal);
        Assert.Single(_server.To(Endpoint));
    }

    [Fact]
    public async Task Provision_ASessionForAnotherAccount_IsRefusedAndRevoked()
    {
        _server.Respond = r => Host(r, _ => Provisioned(sub: "did:plc:mallory"));

        var thrown = await Assert.ThrowsAsync<OAuthException>(() => Client().ProvisionGroupAsync(Pds, ServiceAuth, Request));

        Assert.Equal("did_mismatch", thrown.Error);
        var revoked = Assert.Single(_server.To(RevocationEndpoint.AbsolutePath));
        Assert.Equal("group-rt", revoked.Form["token"]);
        Assert.Equal("refresh_token", revoked.Form["token_type_hint"]);
    }

    [Fact]
    public async Task Provision_ASpaceThatIsNotASpaceUri_IsRefusedAndRevoked()
    {
        _server.Respond = r => Host(r, _ => Provisioned(meta: "https://groups.example.com/meta"));

        var thrown = await Assert.ThrowsAsync<OAuthException>(() => Client().ProvisionGroupAsync(Pds, ServiceAuth, Request));

        Assert.Equal("token_error", thrown.Error);
        Assert.Contains("meta space", thrown.Message, StringComparison.Ordinal);
        Assert.Single(_server.To(RevocationEndpoint.AbsolutePath));
    }

    [Fact]
    public async Task Provision_ASessionWithoutAtproto_IsRefused()
    {
        _server.Respond = r => Host(r, _ => Provisioned(scope: "include:org.atgrp.authManageMembers"));

        var thrown = await Assert.ThrowsAsync<OAuthException>(() => Client().ProvisionGroupAsync(Pds, ServiceAuth, Request));

        Assert.Equal("invalid_scope", thrown.Error);
        Assert.Single(_server.To(RevocationEndpoint.AbsolutePath));
    }

    [Fact]
    public async Task Provision_AScopeWithoutAtproto_IsRefusedBeforeAnythingIsSent()
    {
        var request = new ProvisionGroupRequest { Handle = Request.Handle, DisplayName = "Hikers", Scope = "include:org.atgrp.authManageMembers" };

        await Assert.ThrowsAsync<ArgumentException>(() => Client().ProvisionGroupAsync(Pds, ServiceAuth, request));

        Assert.Empty(_server.Requests);
    }

    [Fact]
    public async Task Provision_ByAConfidentialClient_CarriesAnAssertionForTheHostsIssuer()
    {
        _server.Respond = r => Host(r);
        var key = OAuthClientKey.Generate("key-1");
        _owned.Add(key);
        var client = new OAuthClient(
            new OAuthOptions
            {
                ClientMetadata = new OAuthClientMetadata
                {
                    ClientId = ClientId,
                    RedirectUris = [RedirectUri],
                    TokenEndpointAuthMethod = "private_key_jwt",
                    TokenEndpointAuthSigningAlg = "ES256",
                    Jwks = OAuthClientKey.CreateKeySet([key]),
                },
                ClientKeys = [key],
                HttpClient = _http,
                IdentityResolver = AliceIdentity(),
            },
            NullLogger.Instance)
        {
            NonceCache = new DPoPNonceCache(),
        };
        _owned.Add(client);

        var group = await client.ProvisionGroupAsync(Pds, ServiceAuth, Request);

        var body = JsonDocument.Parse(Assert.Single(_server.To(Endpoint)).Body!).RootElement;
        Assert.Equal("urn:ietf:params:oauth:client-assertion-type:jwt-bearer", body.GetProperty("clientAssertionType").GetString());
        Assert.True(Jwt.TryDecode(body.GetProperty("clientAssertion").GetString()!, out var assertion, out var error), error);
        Assert.Equal(Issuer, assertion.Payload.GetProperty("aud").GetString());
        Assert.Equal(ClientId, assertion.Payload.GetProperty("iss").GetString());
        Assert.Equal("key-1", assertion.Header.GetProperty("kid").GetString());
        Assert.Equal("key-1", group.Session.ClientKeyId);
    }

    [Fact]
    public async Task StartAuthorization_WithAScope_AsksForItInsteadOfTheClientsOwn()
    {
        _server.Respond = AuthorizationServer;
        const string scope = "atproto include:org.atgrp.authParticipate";

        await Client().StartAuthorizationAsync(AliceHandle.Value, RedirectUri, new OAuthAuthorizationOptions { Scope = scope });

        Assert.Equal(scope, Assert.Single(_server.To("/oauth/par")).Form["scope"]);
    }

    [Fact]
    public async Task StartAuthorization_WithAScopeWithoutAtproto_Throws()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Client().StartAuthorizationAsync(
            AliceHandle.Value, RedirectUri, new OAuthAuthorizationOptions { Scope = "include:org.atgrp.authParticipate" }));

        Assert.Empty(_server.Requests);
    }
}
