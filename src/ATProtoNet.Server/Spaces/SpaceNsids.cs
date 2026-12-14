namespace ATProtoNet.Server.Spaces;

/// <summary>The Lexicon NSIDs the space server implements, grouped by who serves them.</summary>
public static class SpaceNsids
{
    // ── Served by a repo host ─────────────────────────────────

    /// <summary><c>com.atproto.space.getRecord</c>.</summary>
    public const string GetRecord = "com.atproto.space.getRecord";

    /// <summary><c>com.atproto.space.listRecords</c>.</summary>
    public const string ListRecords = "com.atproto.space.listRecords";

    /// <summary><c>com.atproto.space.getLatestCommit</c>.</summary>
    public const string GetLatestCommit = "com.atproto.space.getLatestCommit";

    /// <summary><c>com.atproto.space.getRepo</c>.</summary>
    public const string GetRepo = "com.atproto.space.getRepo";

    /// <summary><c>com.atproto.space.listRepoOps</c>.</summary>
    public const string ListRepoOps = "com.atproto.space.listRepoOps";

    /// <summary><c>com.atproto.space.getBlob</c>.</summary>
    public const string GetBlob = "com.atproto.space.getBlob";

    /// <summary><c>com.atproto.space.listBlobs</c>.</summary>
    public const string ListBlobs = "com.atproto.space.listBlobs";

    /// <summary><c>com.atproto.space.notifyCredentialsRevoked</c>.</summary>
    public const string NotifyCredentialsRevoked = "com.atproto.space.notifyCredentialsRevoked";

    // ── Served by a space authority ───────────────────────────

    /// <summary><c>com.atproto.space.authorizeSpaceSync</c>.</summary>
    public const string AuthorizeSpaceSync = "com.atproto.space.authorizeSpaceSync";

    /// <summary><c>com.atproto.space.listWriters</c>.</summary>
    public const string ListWriters = "com.atproto.space.listWriters";

    /// <summary><c>com.atproto.space.notifyRepoUpdate</c>.</summary>
    public const string NotifyRepoUpdate = "com.atproto.space.notifyRepoUpdate";

    // ── Served to a space's authority, which administers it ─────

    /// <summary><c>com.atproto.space.createSpace</c>.</summary>
    public const string CreateSpace = "com.atproto.space.createSpace";

    /// <summary><c>com.atproto.space.getSpace</c>.</summary>
    public const string GetSpace = "com.atproto.space.getSpace";

    /// <summary><c>com.atproto.space.updateSpace</c>.</summary>
    public const string UpdateSpace = "com.atproto.space.updateSpace";

    /// <summary><c>com.atproto.space.deleteSpace</c>.</summary>
    public const string DeleteSpace = "com.atproto.space.deleteSpace";

    /// <summary><c>com.atproto.space.removeWriter</c>.</summary>
    public const string RemoveWriter = "com.atproto.space.removeWriter";

    /// <summary><c>com.atproto.memberspace.putMembers</c>.</summary>
    public const string PutMembers = "com.atproto.memberspace.putMembers";

    /// <summary><c>com.atproto.memberspace.removeMembers</c>.</summary>
    public const string RemoveMembers = "com.atproto.memberspace.removeMembers";

    /// <summary><c>com.atproto.memberspace.listMembers</c>.</summary>
    public const string ListMembers = "com.atproto.memberspace.listMembers";

    // ── Served by a syncer ──────────────────────────────────────

    /// <summary><c>com.atproto.space.confirmRegistration</c>.</summary>
    public const string ConfirmRegistration = "com.atproto.space.confirmRegistration";

    /// <summary><c>com.atproto.space.notifySpaceUpdate</c>.</summary>
    public const string NotifySpaceUpdate = "com.atproto.space.notifySpaceUpdate";

    // ── Served by a managing app ────────────────────────────────

    /// <summary><c>com.atproto.managedspace.checkAccess</c>.</summary>
    public const string CheckAccess = "com.atproto.managedspace.checkAccess";
}
