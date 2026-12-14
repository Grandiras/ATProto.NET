using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
using ATProtoNet.Crypto;
using ATProtoNet.Http;
using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ATProtoNet.Spaces;

/// <summary>A space credential together with the key it is bound to.</summary>
/// <remarks>
/// The credential is not a bearer token. It grants read access to a whole space and is presented
/// to every repo host in it, so as a bearer token it would be a shared secret — a host given one
/// in order to serve its own repo could replay it against every other host in the space. It is
/// bound at issuance to a key held by the requester, and every request carries an HTTP message
/// signature by that key (see <see cref="SpaceHttpSignature"/>) naming the DID it is addressed to.
/// </remarks>
public sealed class SpaceCredential : IDisposable
{
    private bool _disposed;

    internal SpaceCredential(SpaceUri space, SpaceToken token, AtProtoKey key, Tid? spaceRev)
    {
        Space = space;
        Token = token;
        Key = key;
        SpaceRev = spaceRev;
    }

    /// <summary>The space this credential reads.</summary>
    public SpaceUri Space { get; }

    /// <summary>The parsed credential.</summary>
    public SpaceToken Token { get; }

    /// <summary>The space's revision when the credential was issued, or <see langword="null"/> before its first update.</summary>
    /// <remarks>A syncer whose checkpoint is an earlier one has missed updates, and catches up with <see cref="SpaceSyncer.ListChangedReposAsync"/>.</remarks>
    public Tid? SpaceRev { get; }

    /// <summary>The credential as it should be presented under the <c>Atproto-Space-Credential</c> scheme.</summary>
    public string Raw => Token.Raw;

    /// <summary>When the credential expires.</summary>
    public DateTimeOffset ExpiresAt => Token.ExpiresAt;

    /// <summary>The key the credential is bound to, which signs every request made with it.</summary>
    /// <remarks>
    /// A fresh P-256 keypair is generated per credential and need only outlive it — it is disposed
    /// along with the credential.
    /// </remarks>
    public AtProtoKey Key { get; }

    /// <summary>Whether the credential is expired as of <paramref name="now"/>.</summary>
    /// <param name="now">The instant to check against. Defaults to the current time.</param>
    public bool IsExpired(DateTimeOffset? now = null) => Token.IsExpired(now);

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        Key.Dispose();
    }
}

/// <summary>Configuration for a <see cref="SpaceCredentialProvider"/>.</summary>
public sealed class SpaceCredentialOptions
{
    /// <summary>Produces the application's client attestation for a given space host audience, or <see langword="null"/> when the application is a public client.</summary>
    /// <remarks>
    /// <para>Only a space that gates on app identity requires one, but whether it does is not
    /// advertised, and an authority may not hold a valid attestation against a request that needed
    /// none. So it is sent with every request for a credential once this is set.</para>
    /// <para>The attestation is a <c>private_key_jwt</c> client assertion — the same shape a
    /// confidential client already presents to its authorization server — but addressed to the
    /// space authority rather than to the PDS.</para>
    /// </remarks>
    public Func<string, CancellationToken, Task<string>>? ClientAttestationFactory { get; init; }

    /// <summary>Names the endpoint to register for notifications of updates to a space, or <see langword="null"/> not to register for it.</summary>
    /// <remarks>
    /// <para>It is sent with every request for a credential, and the registration lasts as long as the
    /// latest one. Keep it alive by calling <see cref="SpaceCredentialProvider.GetCredentialAsync"/> before
    /// each expiry; a syncer that lets it lapse is told once, in place of the next update.</para>
    /// <para>The space host calls <c>com.atproto.space.confirmRegistration</c> on the endpoint before it
    /// answers, and refuses the credential with <see cref="SpaceErrors.RegistrationNotConfirmed"/> when that
    /// fails. <c>ATProtoNet.Server</c>'s <c>AddSpaceNotificationReceiver</c> serves both methods.</para>
    /// </remarks>
    public Func<SpaceUri, CancellationToken, Task<SpaceNotifyEndpoint?>>? NotifyEndpointFactory { get; init; }

    /// <summary>How long before expiry a cached credential is renewed. Defaults to one minute.</summary>
    /// <remarks>A credential that lives less than twice this is renewed half-way through its life instead, so a short-lived credential is not minted anew for every call.</remarks>
    public TimeSpan RenewalWindow { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>Resolves a space authority or repo host DID to its endpoint. Supply this to override DID document resolution, e.g. to point a test at a local PDS.</summary>
    public Func<Did, CancellationToken, Task<string>>? HostResolver { get; init; }
}

/// <summary>Obtains and caches space credentials, and hands out readers bound to individual repo hosts.</summary>
/// <remarks>
/// <para>This runs the credential flow end to end. The application asks the user's PDS for a
/// <see cref="SpaceTokenType.Delegation">delegation token</see>, presents it to the space
/// authority together with a fresh key (and a client attestation, if one is configured), and
/// receives a <see cref="SpaceCredential"/> bound to that key. From then on it reads each member's
/// repo from that member's own host, with the credential and a signature addressed to that
/// member.</para>
/// <para>An application serving many users of a space does <b>not</b> need a credential per
/// user. It may obtain one using any single user's session and fan the resulting data out from
/// its own copy — which is also what keeps the number of distinct syncers per repo low enough
/// for PDSes to serve without a relay in between. It loses access only when it loses every OAuth
/// session for the space and can no longer renew.</para>
/// </remarks>
/// <example>
/// <code>
/// await using var provider = new SpaceCredentialProvider(client);
///
/// var space = SpaceUri.Parse("at:space/did:plc:abc123/com.atmoboards.forum/default");
/// using var host = await provider.CreateReaderForRepoAsync(space, space.Authority);
/// await foreach (var writer in host.Space.EnumerateWritersAsync(space))
/// {
///     if (writer is not SpaceRepoWrite)
///         continue;
///
///     using var reader = await provider.CreateReaderForRepoAsync(space, writer.Repo);
///     await using var download = await reader.Space.GetRepoAsync(space, writer.Repo);
///     foreach (var record in (await download.ReadAsync()).Records)
///         Console.WriteLine(record.Path);
/// }
/// </code>
/// </example>
public sealed class SpaceCredentialProvider : IAsyncDisposable, IDisposable
{
    private readonly AtProtoClient? _client;
    private readonly SpaceCredentialOptions _options;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly IDidResolver _didResolver;
    private readonly bool _ownsDidResolver;
    private readonly ILogger _logger;

    // The current credential per space, read without a lock, and the one mint per space in flight.
    // A slow authority never delays a cache hit, or a mint, for any other space.
    private readonly ConcurrentDictionary<string, SpaceCredential> _credentials = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task<SpaceCredential>>> _mints = new(StringComparer.Ordinal);

    // Guards storing, retiring and disposing credentials, so Dispose never races a mint's result.
    private readonly object _state = new();

    // Credentials a renewal replaced, kept for the readers still holding them until they expire.
    private readonly List<SpaceCredential> _superseded = [];
    private readonly CancellationTokenSource _disposing = new();
    private volatile bool _disposed;

    /// <summary>Creates a provider that mints delegation tokens through <paramref name="client"/>'s session.</summary>
    /// <param name="client">
    /// An authenticated client for the acting user's PDS. Its session must hold a covering
    /// <c>space:</c> scope with a <c>read</c> grant, which is what confers
    /// <c>getDelegationToken</c>; <c>read_self</c> alone does not. A session signed in with the
    /// account's main password works too; one from an app password is refused. Pass
    /// <see langword="null"/> to act for no account, which reads only spaces open to anyone.
    /// </param>
    /// <param name="options">Optional configuration.</param>
    /// <param name="httpClient">
    /// An <see cref="HttpClient"/> for talking to space authorities and repo hosts, shared by
    /// every reader this provider creates. One is created and owned when omitted. Requests are
    /// sent to absolute URLs, so any <see cref="HttpClient.BaseAddress"/> is ignored.
    /// </param>
    /// <param name="didResolver">
    /// Resolves space authorities and repo hosts. A <see cref="CachingDidResolver"/> is created and
    /// owned when omitted; pass a shared one to reuse its cache across providers.
    /// </param>
    /// <param name="logger">Optional logger.</param>
    public SpaceCredentialProvider(
        AtProtoClient? client,
        SpaceCredentialOptions? options = null,
        HttpClient? httpClient = null,
        IDidResolver? didResolver = null,
        ILogger? logger = null)
    {
        _client = client;
        _options = options ?? new SpaceCredentialOptions();
        _ownsHttpClient = httpClient is null;
        _httpClient = httpClient ?? AtProtoHttp.CreateClient();
        _ownsDidResolver = didResolver is null;
        _didResolver = didResolver ?? new CachingDidResolver();
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>Returns a credential for a space, minting one if none is cached or the cached one is about to expire.</summary>
    /// <param name="space">The space to read.</param>
    /// <param name="forceRenew">Discard any cached credential and mint a fresh one.</param>
    /// <exception cref="SpaceCredentialException">Thrown when the authority refuses to issue one.</exception>
    /// <remarks>
    /// <para>Concurrent callers for one space share a single mint, and its outcome: they all get
    /// its credential, or all see its failure, so a refusal costs one exchange (and one delegation
    /// token) rather than one per waiter. A forced renewal joins a mint already in flight — its
    /// credential is newer than the one the caller saw — and otherwise replaces the credential that
    /// was current when it was asked for.</para>
    /// <para>The mint is not tied to any one caller: cancelling <paramref name="cancellationToken"/>
    /// stops this caller waiting, not the exchange the others are waiting on.</para>
    /// </remarks>
    public async Task<SpaceCredential> GetCredentialAsync(
        SpaceUri space,
        bool forceRenew = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        ObjectDisposedException.ThrowIf(_disposed, this);

        _credentials.TryGetValue(space.Value, out var seen);
        if (!forceRenew && IsFresh(seen))
            return seen!;

        while (true)
        {
            var mint = _mints.GetOrAdd(
                space.Value,
                _ => new Lazy<Task<SpaceCredential>>(() => MintAndStoreAsync(space, seen, forceRenew)));
            var credential = await mint.Value.WaitAsync(cancellationToken).ConfigureAwait(false);

            // A mint that had just stored the very credential to renew is not a renewal of it.
            if (!forceRenew || !ReferenceEquals(credential, seen))
                return credential;
        }
    }

    // The one mint in flight for a space: stores its credential and retires the one it replaces, then
    // steps aside for the next.
    private async Task<SpaceCredential> MintAndStoreAsync(SpaceUri space, SpaceCredential? seen, bool forceRenew)
    {
        try
        {
            // A mint that finished just before this one started may already have done the job.
            // It counts unless this was a forced renewal of exactly the credential still current.
            _credentials.TryGetValue(space.Value, out var current);
            if (IsFresh(current) && (!forceRenew || !ReferenceEquals(current, seen)))
                return current!;

            var credential = await MintAsync(space, forceRenew, _disposing.Token).ConfigureAwait(false);

            lock (_state)
            {
                if (_disposed)
                {
                    credential.Dispose();
                    throw new ObjectDisposedException(nameof(SpaceCredentialProvider));
                }

                _credentials.TryGetValue(space.Value, out var replaced);
                _credentials[space.Value] = credential;
                if (replaced is not null)
                    RetireLocked(replaced);
            }

            return credential;
        }
        catch (SpaceCredentialException ex) when (ex.Error == SpaceErrors.SpaceDeleted)
        {
            // Whoever asks next must hear that the space is gone, not be handed what is left of its access.
            lock (_state)
                if (_credentials.TryRemove(space.Value, out var stale))
                    RetireLocked(stale);
            throw;
        }
        finally
        {
            _mints.TryRemove(space.Value, out _);
        }
    }

    // Fresh until it is about to expire, by the expiry the authority actually gave it.
    private bool IsFresh(SpaceCredential? credential) =>
        credential is not null &&
        DateTimeOffset.UtcNow < credential.ExpiresAt - Min(_options.RenewalWindow, (credential.ExpiresAt - credential.Token.IssuedAt) / 2);

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    // Keeps a replaced credential for the readers still holding it, and disposes the ones that have
    // expired, which no reader can use any more.
    //
    // A renewed credential does not invalidate the readers already holding the old one — they keep
    // signing with its key until they are done — so it is not disposed on the spot. Once it has expired
    // every host refuses it anyway, and its key can go. That bounds what is kept to about one credential
    // per space, rather than one per renewal for the provider's life.
    private void RetireLocked(SpaceCredential replaced)
    {
        _superseded.Add(replaced);
        for (var i = _superseded.Count - 1; i >= 0; i--)
        {
            if (_superseded[i].IsExpired())
            {
                _superseded[i].Dispose();
                _superseded.RemoveAt(i);
            }
        }
    }

    // The number of replaced credentials still kept for their readers, for tests.
    internal int SupersededCount
    {
        get
        {
            lock (_state)
                return _superseded.Count;
        }
    }

    /// <summary>Creates a reader for one repo host, authenticated with this space's credential.</summary>
    /// <param name="space">The space to read.</param>
    /// <param name="hostUrl">The repo host's base URL.</param>
    /// <returns>A reader the caller is responsible for disposing.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="hostUrl"/> is not an absolute http(s) URL, or has a query or fragment.
    /// </exception>
    public async Task<SpaceReader> CreateReaderAsync(
        SpaceUri space, string hostUrl, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hostUrl);

        if (!AtProtoHttp.TryNormalizeBaseUrl(hostUrl, out _))
            throw new ArgumentException($"'{hostUrl}' is not an absolute http(s) URL without a query or fragment.", nameof(hostUrl));

        var credential = await GetCredentialAsync(space, cancellationToken: cancellationToken).ConfigureAwait(false);
        return new SpaceReader(hostUrl, credential, _httpClient, _didResolver, _logger);
    }

    /// <summary>Resolves an account's repo host from its DID document and creates a reader for it.</summary>
    /// <param name="space">The space to read.</param>
    /// <param name="repoDid">The DID of the account whose repo is to be read.</param>
    /// <returns>A reader the caller is responsible for disposing.</returns>
    public async Task<SpaceReader> CreateReaderForRepoAsync(
        SpaceUri space, Did repoDid, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repoDid);

        var host = await ResolveHostAsync(repoDid, cancellationToken).ConfigureAwait(false);
        return await CreateReaderAsync(space, host, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Resolves the endpoint that answers for a DID, as a repo host or as a space host: its PDS.</summary>
    /// <param name="did">The DID to resolve.</param>
    /// <exception cref="SpaceCredentialException">
    /// Thrown when the DID does not resolve, or publishes no PDS with an absolute http(s) URL free of a
    /// query and fragment.
    /// </exception>
    public Task<string> ResolveHostAsync(Did did, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(did);

        return ResolveHostAsync(did, refresh: false, cancellationToken);
    }

    private async Task<string> ResolveHostAsync(Did did, bool refresh, CancellationToken cancellationToken)
    {
        if (_options.HostResolver is not null)
            return await _options.HostResolver(did, cancellationToken).ConfigureAwait(false);

        Identity.DidDocument document;
        try
        {
            document = await (refresh
                ? _didResolver.RefreshAsync(did, cancellationToken)
                : _didResolver.ResolveAsync(did, cancellationToken)).ConfigureAwait(false);
        }
        catch (DidResolutionException ex)
        {
            throw new SpaceCredentialException($"Could not resolve '{did}': {ex.Message}", ex);
        }

        var endpoint = document.GetPdsEndpoint()?.OriginalString
            ?? throw new SpaceCredentialException($"'{did}' publishes no PDS endpoint with an absolute http(s) URL.");
        return AtProtoHttp.TryNormalizeBaseUrl(endpoint, out _)
            ? endpoint
            : throw new SpaceCredentialException($"'{did}' publishes an unusable PDS endpoint '{endpoint}'.");
    }

    private async Task<SpaceCredential> MintAsync(SpaceUri space, bool forceRenew, CancellationToken cancellationToken)
    {
        // A forced renewal may be because the authority moved to another PDS.
        var authorityHost = await ResolveHostAsync(space.Authority, refresh: forceRenew, cancellationToken).ConfigureAwait(false);
        var endpoint = new Uri(
            AtProtoHttp.NormalizeBaseUrl(authorityHost),
            "xrpc/com.atproto.space.authorizeSpaceSync");

        // A fresh keypair per credential, discarded when the credential expires.
        var key = AtProtoCrypto.GenerateP256Key();
        try
        {
            var attestation = _options.ClientAttestationFactory is { } attest
                ? await attest(space.HostAudience, cancellationToken).ConfigureAwait(false)
                : null;
            var notify = _options.NotifyEndpointFactory is { } register
                ? await register(space, cancellationToken).ConfigureAwait(false)
                : null;

            // Single-use and 60 seconds long, so it is fetched immediately before the exchange.
            var delegation = _client is null
                ? null
                : await _client.Space.GetDelegationTokenAsync(space, cancellationToken).ConfigureAwait(false);

            var response = await ExchangeAsync(
                endpoint,
                new AuthorizeSpaceSyncRequest
                {
                    Space = space,
                    CredentialKey = key.ToDidKey(),
                    DelegationToken = delegation?.Token,
                    ClientAttestation = attestation,
                    Notify = notify,
                },
                cancellationToken).ConfigureAwait(false);

            var token = SpaceTokens.Parse(SpaceTokenType.Credential, response.Credential);

            if (!string.Equals(token.ConfirmationKeyId, key.ToDidKey(), StringComparison.Ordinal))
            {
                throw new SpaceCredentialException(
                    "The authority issued a credential bound to a different key than the one this " +
                    "application asked for.");
            }

            if (!string.Equals(token.Subject, space.Value, StringComparison.Ordinal))
                throw new SpaceCredentialException($"The authority issued a credential for '{token.Subject}', not {space}.");

            return new SpaceCredential(space, token, key, response.SpaceRev);
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    private async Task<AuthorizeSpaceSyncResponse> ExchangeAsync(
        Uri endpoint, AuthorizeSpaceSyncRequest body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = JsonContent.Create(body, options: AtProtoJsonDefaults.Options),
        };
        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);

        if (response.IsSuccessStatusCode)
        {
            try
            {
                var answer = await response.Content.ReadFromJsonAsync<AuthorizeSpaceSyncResponse>(
                    AtProtoJsonDefaults.Options, cancellationToken).ConfigureAwait(false);
                return string.IsNullOrWhiteSpace(answer?.Credential)
                    ? throw new SpaceCredentialException("The authority returned an empty credential response.")
                    : answer;
            }
            catch (JsonException ex)
            {
                throw new SpaceCredentialException($"The authority's answer is not a credential response: {ex.Message}", ex);
            }
        }

        var error = (await XrpcResponseReader.ReadErrorAsync(response, cancellationToken).ConfigureAwait(false)).Error;
        throw new SpaceCredentialException(
            $"The authority for {body.Space} refused a credential: {error ?? response.StatusCode.ToString()}.",
            error);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (_state)
        {
            if (_disposed)
                return;

            _disposed = true;

            foreach (var credential in _credentials.Values)
                credential.Dispose();
            _credentials.Clear();

            foreach (var credential in _superseded)
                credential.Dispose();
            _superseded.Clear();
        }

        // A mint in flight stops; one that completes anyway disposes its own credential, since it
        // stores under the same lock that has now seen _disposed.
        _disposing.Cancel();
        _disposing.Dispose();

        if (_ownsDidResolver && _didResolver is IDisposable disposable)
            disposable.Dispose();
        if (_ownsHttpClient)
            _httpClient.Dispose();
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>Reads a space from one repo host, authenticated with a space credential rather than OAuth.</summary>
/// <remarks>
/// <para>Every request carries <c>Authorization: Atproto-Space-Credential &lt;credential&gt;</c> together with a
/// signature by the credential's bound key over it and the DID the request is addressed to — the
/// repo's owner for a repo operation — so the credential cannot be replayed by a host against
/// another account's repo.</para>
/// <para>Commits, repos and single records are authenticated by a MAC the host computes for the one
/// request, which <see cref="Space"/> asks for and checks.</para>
/// <para>A reader holds the credential it was created with and does not renew it, so one kept
/// past that credential's expiry (ten minutes by default) starts failing. Create readers per sync
/// pass rather than caching them for the lifetime of a long-running syncer.</para>
/// </remarks>
public sealed class SpaceReader : IDisposable
{
    private readonly XrpcClient _xrpc;

    internal SpaceReader(
        string hostUrl, SpaceCredential credential, HttpClient httpClient, IDidResolver didResolver, ILogger logger)
    {
        Credential = credential;
        HostUrl = hostUrl.TrimEnd('/');

        // The transport addresses its host with absolute URIs, so every reader shares the
        // provider's HttpClient and connection pool, however many hosts a syncer walks.
        _xrpc = new XrpcClient(httpClient, AtProtoHttp.NormalizeBaseUrl(HostUrl), logger);
        _xrpc.SetSpaceCredential(credential.Raw, credential.Key, credential.Space.Authority);

        Space = new SpaceClient(_xrpc, didResolver);
    }

    /// <summary>The repo host this reader talks to.</summary>
    public string HostUrl { get; }

    /// <summary>The credential this reader presents.</summary>
    public SpaceCredential Credential { get; }

    /// <summary>The <c>com.atproto.space.*</c> endpoints on this host.</summary>
    public SpaceClient Space { get; }

    /// <summary>Releases nothing: the reader borrows its provider's <see cref="HttpClient"/> and credential, which the provider disposes. Kept so a reader can be scoped with <c>using</c> as the provider's examples do.</summary>
    public void Dispose()
    {
    }
}

/// <summary>Thrown when a space credential cannot be obtained, or the authority issues one that does not match what was asked for.</summary>
public sealed class SpaceCredentialException : AtProtoException
{
    /// <summary>Creates a new exception with the given message and optional XRPC error name.</summary>
    /// <param name="message">A description of what went wrong.</param>
    /// <param name="error">The XRPC error name the authority returned, if any. See <see cref="SpaceErrors"/>.</param>
    public SpaceCredentialException(string message, string? error = null) : base(message)
    {
        Error = error;
    }

    /// <summary>Creates a new exception with the given message and cause.</summary>
    /// <param name="message">A description of what went wrong.</param>
    /// <param name="innerException">The underlying cause.</param>
    public SpaceCredentialException(string message, Exception innerException) : base(message, innerException)
    {
    }

    /// <summary>The XRPC error name the authority returned, if any. See <see cref="SpaceErrors"/>.</summary>
    /// <remarks>
    /// <see cref="SpaceErrors.SpaceDeleted"/> is the durable signal that a space is gone: a
    /// syncer that missed the deletion notification learns it here, on its next renewal, and
    /// should drop every copy it holds. A renewal that fails for any other reason says nothing
    /// about the space, and the syncer keeps its copy.
    /// </remarks>
    public string? Error { get; }
}
