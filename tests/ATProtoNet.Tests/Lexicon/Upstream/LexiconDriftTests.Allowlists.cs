namespace ATProtoNet.Tests.Lexicon.Upstream;

using AtProto = ATProtoNet.Lexicon.Com.AtProto;
using Atgrp = ATProtoNet.Lexicon.Org.Atgrp;
using Bsky = ATProtoNet.Lexicon.App.Bsky;
using Chat = ATProtoNet.Lexicon.Chat.Bsky;
using DataModel = ATProtoNet.Models;
using Ozone = ATProtoNet.Lexicon.Tools.Ozone;
using Site = ATProtoNet.Lexicon.Site.Standard;

public partial class LexiconDriftTests
{
    /// <summary>
    /// The upstream def of each model whose name does not lead to it (see
    /// <see cref="ResolveByConvention"/>). A reference is <c>nsid#def</c>, a record's
    /// <c>nsid</c>, or a method's <c>nsid#input</c> / <c>nsid#output</c> / <c>nsid#params</c>.
    /// </summary>
    private static readonly Dictionary<Type, string> DefOf = new()
    {
        [typeof(DataModel.StrongRef)] = "com.atproto.repo.strongRef",
        [typeof(DataModel.Label)] = "com.atproto.label.defs#label",

        [typeof(Bsky.Actor.LabelerPreferenceItem)] = "app.bsky.actor.defs#labelerPrefItem",
        [typeof(Bsky.AgeAssurance.AgeAssuranceState)] = "app.bsky.ageassurance.defs#state",
        [typeof(Bsky.AgeAssurance.AgeAssuranceStateMetadata)] = "app.bsky.ageassurance.defs#stateMetadata",
        [typeof(Bsky.AgeAssurance.AgeAssuranceConfig)] = "app.bsky.ageassurance.defs#config",
        [typeof(Bsky.AgeAssurance.AgeAssuranceRegion)] = "app.bsky.ageassurance.defs#configRegion",
        [typeof(Bsky.Embed.EmbedImage)] = "app.bsky.embed.images#image",
        [typeof(Bsky.Embed.ImageViewItem)] = "app.bsky.embed.images#viewImage",
        [typeof(Bsky.Embed.ExternalInfo)] = "app.bsky.embed.external#external",
        [typeof(Bsky.Embed.ExternalViewInfo)] = "app.bsky.embed.external#viewExternal",
        [typeof(Bsky.Embed.ExternalViewSource)] = "app.bsky.embed.external#viewExternalSource",
        [typeof(Bsky.Embed.ExternalViewSourceTheme)] = "app.bsky.embed.external#viewExternalSourceTheme",
        [typeof(Bsky.Embed.ColorRgb)] = "app.bsky.embed.external#colorRGB",
        [typeof(Bsky.Embed.VideoCaption)] = "app.bsky.embed.video#caption",
        [typeof(Bsky.Feed.ReplyRef)] = "app.bsky.feed.post#replyRef",
        [typeof(Bsky.Feed.SelfLabelValue)] = "com.atproto.label.defs#selfLabel",
        [typeof(Bsky.Feed.PostViewerState)] = "app.bsky.feed.defs#viewerState",
        [typeof(Bsky.Feed.FeedReplyRef)] = "app.bsky.feed.defs#replyRef",
        // getTimeline, getAuthorFeed, getFeed and getListFeed share one output shape.
        [typeof(Bsky.Feed.FeedResponse)] = "app.bsky.feed.getTimeline#output",
        [typeof(Bsky.Feed.LikeInfo)] = "app.bsky.feed.getLikes#like",
        [typeof(Bsky.Feed.DescribeFeedGeneratorFeed)] = "app.bsky.feed.describeFeedGenerator#feed",
        [typeof(Bsky.Graph.StarterPackFeedItem)] = "app.bsky.graph.starterpack#feedItem",
        [typeof(Bsky.Labeler.LabelValueDefinition)] = "com.atproto.label.defs#labelValueDefinition",
        [typeof(Bsky.Labeler.LabelValueDefinitionStrings)] = "com.atproto.label.defs#labelValueDefinitionStrings",
        [typeof(Bsky.Labeler.GetLabelerServicesResponse)] = "app.bsky.labeler.getServices#output",
        [typeof(Bsky.Notification.NotificationView)] = "app.bsky.notification.listNotifications#notification",
        [typeof(Bsky.Notification.NotificationPreferences)] = "app.bsky.notification.defs#preferences",
        [typeof(Bsky.Notification.NotificationPreference)] = "app.bsky.notification.defs#preference",
        [typeof(Bsky.RichText.FacetIndex)] = "app.bsky.richtext.facet#byteSlice",
        // getPostThreadV2 and getPostThreadOtherV2 each declare a threadItem of the same shape.
        [typeof(Bsky.Unspecced.ThreadItem)] = "app.bsky.unspecced.getPostThreadV2#threadItem",

        [typeof(Chat.Convo.ChatMemberView)] = "chat.bsky.actor.defs#profileViewBasic",
        [typeof(Chat.Convo.MessageSender)] = "chat.bsky.convo.defs#messageViewSender",
        [typeof(Chat.Convo.BatchMessageItem)] = "chat.bsky.convo.sendMessageBatch#batchItem",
        [typeof(Chat.Convo.MessageReplyRef)] = "chat.bsky.convo.defs#replyRef",
        // Every method answering {convo} shares this output: muteConvo, unmuteConvo, updateRead,
        // lockConvo, unlockConvo, and the group's createGroup, editGroup, removeMembers and
        // approveJoinRequest. addReaction and removeReaction share MessageOutput.
        [typeof(Chat.Convo.ConvoOutput)] = "chat.bsky.convo.muteConvo#output",
        [typeof(Chat.Convo.MessageOutput)] = "chat.bsky.convo.addReaction#output",
        // createJoinLink, editJoinLink, enableJoinLink and disableJoinLink share this output.
        [typeof(Chat.Group.JoinLinkOutput)] = "chat.bsky.group.createJoinLink#output",
        [typeof(Chat.Moderation.ModerationConvoView)] = "chat.bsky.moderation.defs#convoView",
        [typeof(Chat.Moderation.ChatActorMetadata)] = "chat.bsky.moderation.getActorMetadata#metadata",
        [typeof(Chat.Notification.ChatNotificationPreferences)] = "chat.bsky.notification.defs#preferences",

        [typeof(AtProto.Space.SpaceNotifyEndpoint)] = "com.atproto.space.authorizeSpaceSync#notify",
        [typeof(AtProto.Space.ListSpaceWritersResponse)] = "com.atproto.space.listWriters#output",
        [typeof(AtProto.Space.GetSpaceRecordResponse)] = "com.atproto.space.getRecord#output",
        [typeof(AtProto.Space.SpaceRecordView)] = "com.atproto.space.listRecords#record",
        [typeof(AtProto.Space.ListSpaceRecordsResponse)] = "com.atproto.space.listRecords#output",
        [typeof(AtProto.Space.ListSpaceBlobsResponse)] = "com.atproto.space.listBlobs#output",
        [typeof(AtProto.Space.GetSpaceLatestCommitResponse)] = "com.atproto.space.getLatestCommit#output",
        [typeof(AtProto.Space.SpaceRepoOpEntry)] = "com.atproto.space.listRepoOps#opEntry",
        [typeof(AtProto.Space.ListSpaceRepoOpsResponse)] = "com.atproto.space.listRepoOps#output",
        [typeof(AtProto.Space.CreateSpaceRecordRequest)] = "com.atproto.space.createRecord#input",
        [typeof(AtProto.Space.PutSpaceRecordRequest)] = "com.atproto.space.putRecord#input",
        [typeof(AtProto.Space.DeleteSpaceRecordRequest)] = "com.atproto.space.deleteRecord#input",
        [typeof(AtProto.Space.ApplySpaceWritesRequest)] = "com.atproto.space.applyWrites#input",
        [typeof(AtProto.Space.ApplySpaceWritesResponse)] = "com.atproto.space.applyWrites#output",
        // removeWriter and clearRecords share one request shape.
        [typeof(AtProto.Space.SpaceRepoRequest)] = "com.atproto.space.removeWriter#input",
        [typeof(AtProto.Space.SpaceReference)] = "com.atproto.space.deleteSpace#input",
        [typeof(AtProto.Space.ConfirmSpaceRegistrationRequest)] = "com.atproto.space.confirmRegistration#input",
        [typeof(AtProto.Space.ConfirmSpaceRegistrationResponse)] = "com.atproto.space.confirmRegistration#output",
        // createRecord and putRecord share this output.
        [typeof(AtProto.Space.SpaceWriteResult)] = "com.atproto.space.createRecord#output",
        [typeof(AtProto.Memberspace.SpaceMember)] = "com.atproto.memberspace.defs#member",
        [typeof(AtProto.Memberspace.PutSpaceMembersRequest)] = "com.atproto.memberspace.putMembers#input",
        [typeof(AtProto.Memberspace.RemoveSpaceMembersRequest)] = "com.atproto.memberspace.removeMembers#input",
        [typeof(AtProto.Memberspace.ListSpaceMembersResponse)] = "com.atproto.memberspace.listMembers#output",
        [typeof(AtProto.Managedspace.CheckSpaceAccessResponse)] = "com.atproto.managedspace.checkAccess#output",

        [typeof(AtProto.Admin.AccountInfo)] = "com.atproto.admin.defs#accountView",
        [typeof(AtProto.Admin.SubjectStatusDetail)] = "com.atproto.admin.defs#statusAttr",
        [typeof(AtProto.Admin.AdminDeleteAccountRequest)] = "com.atproto.admin.deleteAccount#input",
        // disableAccountInvites and enableAccountInvites share one request shape.
        [typeof(AtProto.Admin.AccountInvitesRequest)] = "com.atproto.admin.disableAccountInvites#input",
        // notifyOfUpdate and requestCrawl share one request shape.
        [typeof(AtProto.Sync.HostnameRequest)] = "com.atproto.sync.requestCrawl#input",
        // addValues and deleteValues share one request shape.
        [typeof(Ozone.Set.SetValuesRequest)] = "tools.ozone.set.addValues#input",
        // assignModerator and unassignModerator share one request shape.
        [typeof(Ozone.Queue.QueueModeratorRequest)] = "tools.ozone.queue.assignModerator#input",
        // addMembers and removeMembers share one request shape.
        [typeof(Chat.Group.GroupMembersRequest)] = "chat.bsky.group.addMembers#input",
        // approveJoinRequest and rejectJoinRequest share one request shape.
        [typeof(Chat.Group.GroupMemberRequest)] = "chat.bsky.group.approveJoinRequest#input",
        // The 10 convo/group endpoints that take only a convoId share one request shape.
        [typeof(Chat.Convo.ConvoIdRequest)] = "chat.bsky.convo.leaveConvo#input",
        // addReaction and removeReaction share one request shape.
        [typeof(Chat.Convo.ConvoReactionRequest)] = "chat.bsky.convo.addReaction#input",
        // finishUpload and abortUpload share one request shape.
        [typeof(Bsky.Video.JobIdRequest)] = "app.bsky.video.finishUpload#input",
        [typeof(AtProto.Label.LabelsEvent)] = "com.atproto.label.subscribeLabels#labels",
        [typeof(AtProto.Label.LabelInfoEvent)] = "com.atproto.label.subscribeLabels#info",
        // createRecord and putRecord share one output shape.
        [typeof(AtProto.Repo.RecordWriteResponse)] = "com.atproto.repo.createRecord#output",
        [typeof(AtProto.Repo.GetRecordResponse<>)] = "com.atproto.repo.getRecord#output",
        [typeof(AtProto.Repo.ListRecordsResponse<>)] = "com.atproto.repo.listRecords#output",
        [typeof(AtProto.Repo.RecordEntry)] = "com.atproto.repo.listRecords#record",
        // One model for the three result variants; createResult declares all of its fields.
        [typeof(AtProto.Repo.ApplyWriteResult)] = "com.atproto.repo.applyWrites#createResult",
        [typeof(AtProto.Repo.MissingBlob)] = "com.atproto.repo.listMissingBlobs#recordBlob",
        // createSession, refreshSession and getSession share one output model.
        [typeof(AtProto.Server.SessionResponse)] = "com.atproto.server.createSession#output",
        [typeof(AtProto.Server.ServerLinks)] = "com.atproto.server.describeServer#links",
        [typeof(AtProto.Server.ServerContact)] = "com.atproto.server.describeServer#contact",
        [typeof(AtProto.Server.AppPassword)] = "com.atproto.server.createAppPassword#appPassword",
        [typeof(AtProto.Server.AppPasswordInfo)] = "com.atproto.server.listAppPasswords#appPassword",
        [typeof(AtProto.Sync.RepoInfo)] = "com.atproto.sync.listRepos#repo",
        [typeof(AtProto.Sync.HostInfo)] = "com.atproto.sync.listHosts#host",
        [typeof(AtProto.Sync.CollectionRepoInfo)] = "com.atproto.sync.listReposByCollection#repo",
        [typeof(AtProto.Sync.CommitEvent)] = "com.atproto.sync.subscribeRepos#commit",
        [typeof(AtProto.Sync.SyncEvent)] = "com.atproto.sync.subscribeRepos#sync",
        [typeof(AtProto.Sync.IdentityEvent)] = "com.atproto.sync.subscribeRepos#identity",
        [typeof(AtProto.Sync.AccountEvent)] = "com.atproto.sync.subscribeRepos#account",
        [typeof(AtProto.Sync.InfoEvent)] = "com.atproto.sync.subscribeRepos#info",
        [typeof(AtProto.Temp.HandleSuggestion)] = "com.atproto.temp.checkHandleAvailability#suggestion",
        [typeof(AtProto.Lexicon.ResolvedLexicon)] = "com.atproto.lexicon.resolveLexicon#output",

        [typeof(Site.Document.DocumentContributor)] = "site.standard.document#contributor",
        [typeof(Site.Publication.PublicationPreferences)] = "site.standard.publication#preferences",

        [typeof(Ozone.Communication.CommunicationTemplateView)] = "tools.ozone.communication.defs#templateView",
        [typeof(Ozone.Server.OzoneServerConfig)] = "tools.ozone.server.getConfig#output",
        [typeof(Ozone.Server.OzoneViewerConfig)] = "tools.ozone.server.getConfig#viewerConfig",
        [typeof(Ozone.Set.OzoneSetView)] = "tools.ozone.set.defs#setView",
        [typeof(Ozone.Team.TeamMember)] = "tools.ozone.team.defs#member",
        [typeof(Ozone.Safelink.SafelinkEvent)] = "tools.ozone.safelink.defs#event",
        [typeof(Ozone.Setting.SettingOption)] = "tools.ozone.setting.defs#option",
        [typeof(Ozone.Hosting.AccountHistoryEvent)] = "tools.ozone.hosting.getAccountHistory#event",

        [typeof(Atgrp.GroupPolicyGrant)] = "org.atgrp.policy#grant",
        [typeof(Atgrp.GroupJoinRequest)] = "org.atgrp.defs#joinRequest",
        [typeof(Atgrp.GroupRecordRef)] = "com.atproto.repo.strongRef",
        [typeof(Atgrp.RequestJoinGroupRequest)] = "org.atgrp.requestJoin#input",
        [typeof(Atgrp.RequestJoinGroupResponse)] = "org.atgrp.requestJoin#output",
        // leaveGroup and cancelJoinRequest take the same input, a group's DID.
        [typeof(Atgrp.GroupRequest)] = "org.atgrp.leaveGroup#input",
        [typeof(Atgrp.ListGroupJoinRequestsResponse)] = "org.atgrp.listJoinRequests#output",
        [typeof(Atgrp.AddFounderRequest)] = "org.atgrp.internal.addFounder#input",
        [typeof(Atgrp.GetGroupResponse)] = "org.atgrp.internal.getGroup#output",
        [typeof(Atgrp.ListGroupMembersResponse)] = "org.atgrp.internal.listMembers#output",
        [typeof(Atgrp.ProvisionGroupInput)] = "org.atgrp.internal.provisionGroup#input",
        [typeof(Atgrp.ProvisionGroupOutput)] = "org.atgrp.internal.provisionGroup#output",
        [typeof(Atgrp.ProvisionGroupSteward)] = "org.atgrp.internal.defs#accountRef",
        [typeof(Atgrp.GroupActorView)] = "org.atgrp.internal.defs#actorView",
        [typeof(Atgrp.GroupMemberView)] = "org.atgrp.internal.defs#memberView",
        [typeof(Atgrp.GroupRoleRef)] = "org.atgrp.internal.defs#roleRef",
        [typeof(Atgrp.GroupRoleView)] = "org.atgrp.internal.defs#roleView",
        [typeof(Atgrp.GroupSpaceView)] = "org.atgrp.internal.defs#spaceView",
        [typeof(Atgrp.GroupViewerState)] = "org.atgrp.internal.defs#viewerState",
        [typeof(Atgrp.GroupRoleBinding)] = "org.atgrp.internal.defs#roleBinding",
        [typeof(Atgrp.GroupSpaceRef)] = "org.atgrp.internal.defs#spaceRef",
        [typeof(Atgrp.GroupScopeRef)] = "org.atgrp.internal.defs#scopeRef",
        [typeof(Atgrp.GroupCollectionRef)] = "org.atgrp.internal.defs#collectionRef",
    };

    /// <summary>
    /// Models that are not an upstream object, and why.
    /// </summary>
    private static readonly Dictionary<Type, string> NotLexiconObjects = new()
    {
        [typeof(DataModel.BlobRef)] = "The data model's blob, not a Lexicon def.",
        [typeof(DataModel.CidLink)] = "The data model's CID link, not a Lexicon def.",
        [typeof(DataModel.CursorPage<>)] =
            "The base every cursored response derives from, holding the cursor every one has; the derived responses are checked one by one.",
        [typeof(AtProto.Space.SpaceWriterUpdate)] =
            "The base of repoWrite and repoRemoved, holding what both have; the two are checked one by one.",
        [typeof(AtProto.Space.SpaceWriteOp)] =
            "The base of applyWrites' create, update and delete, which are checked one by one.",
        [typeof(AtProto.Space.SpaceWriteOpResult)] =
            "applyWrites' createResult, updateResult and deleteResult in one type, with its $type to tell them apart.",
        [typeof(AtProto.Lexicon.LexiconPermissionSet)] =
            "A permission-set definition: part of the Lexicon language, which is not itself described in Lexicon.",
        [typeof(AtProto.Lexicon.LexiconPermission)] =
            "A permission of a permission-set definition: part of the Lexicon language, which is not itself described in Lexicon.",
        [typeof(AtProto.Identity.DidService)] =
            "A did:plc service entry; the Lexicon types a PLC operation's services as unknown.",
        [typeof(AtProto.Sync.FirehoseEvent)] =
            "The base of the sequenced subscribeRepos variants, holding the seq and time each has; the variants are checked one by one.",
        [typeof(Chat.Convo.ConvoLogEntry)] =
            "The base of the getLog union, holding the rev and convoId every variant has; the variants are checked one by one.",
        [typeof(Chat.Convo.UnknownConvoLogEntry)] =
            "The unknown getLog variant: it keeps the raw object and reads rev and convoId from it.",
        [typeof(Chat.Moderation.ChatModerationEvent)] =
            "The base of the subscribeModEvents union, holding the rev and createdAt every variant has; the variants are checked one by one.",
        [typeof(Chat.Moderation.GroupChatModerationEvent)] =
            "The fields most subscribeModEvents group variants share; the variants are checked one by one.",
        [typeof(Chat.Moderation.UnknownChatModerationEvent)] =
            "The unknown subscribeModEvents variant: it keeps the raw object and reads rev and createdAt from it.",
    };

    /// <summary>
    /// JSON names a model uses that its upstream def does not declare, keyed
    /// <c>Namespace.Type.jsonName</c> (without the <c>ATProtoNet.</c> prefix), and why.
    /// </summary>
    private static readonly Dictionary<string, string> UnknownProperties = new(StringComparer.Ordinal)
    {
        ["Lexicon.Com.AtProto.Lexicon.LexiconSchemaRecord.id"] = LexiconFileField,
        ["Lexicon.Com.AtProto.Lexicon.LexiconSchemaRecord.revision"] = LexiconFileField,
        ["Lexicon.Com.AtProto.Lexicon.LexiconSchemaRecord.description"] = LexiconFileField,
        ["Lexicon.Com.AtProto.Lexicon.LexiconSchemaRecord.defs"] = LexiconFileField,
    };

    private const string LexiconFileField =
        "The meta-schema declares only 'lexicon'; the Lexicon spec's publication section has a schema record carry the fields of a Lexicon file.";

    /// <summary>
    /// Query-parameter keys a call site sends that are not an upstream parameter, keyed
    /// <c>nsid:key</c>, and why.
    /// </summary>
    private static readonly Dictionary<string, string> QueryParamAllowlist = new(StringComparer.Ordinal);

    /// <summary>
    /// Upstream properties a model deliberately does not declare, keyed like
    /// <see cref="UnknownProperties"/>, and why. They still round-trip through
    /// <c>LexObject.ExtensionData</c>.
    /// </summary>
    private static readonly Dictionary<string, string> OmittedProperties = new(StringComparer.Ordinal)
    {
        ["Lexicon.App.Bsky.Feed.PostRecord.entities"] = "Deprecated upstream: replaced by facets.",
        ["Lexicon.App.Bsky.Actor.GetSuggestionsResponse.recId"] = "Deprecated upstream: use recIdStr.",
        ["Lexicon.App.Bsky.Graph.GetSuggestedFollowsByActorResponse.recId"] = "Deprecated upstream: use recIdStr.",
    };

    /// <summary>
    /// Constants in a knownValues class that upstream does not list, keyed <c>Class:value</c>,
    /// and why. An <see cref="ObsoleteAttribute"/> constant needs no entry.
    /// </summary>
    private static readonly Dictionary<string, string> ExtraKnownValues = new(StringComparer.Ordinal)
    {
        ["StandardLabelValues:spam"] = BlueskyModeration,
        ["StandardLabelValues:impersonation"] = BlueskyModeration,
        ["StandardLabelValues:misleading"] = BlueskyModeration,
    };

    private const string BlueskyModeration =
        "Not a global label value, but one Bluesky's moderation labeler (mod.bsky.app) applies.";

    /// <summary>
    /// Upstream knownValues a constant class deliberately lacks, keyed <c>Class:value</c>; a key
    /// ending in <c>*</c> matches a prefix. And why.
    /// </summary>
    private static readonly Dictionary<string, string> MissingKnownValues = new(StringComparer.Ordinal);

    /// <summary>The rows of <see cref="KnownValueLocations"/>, for the theory.</summary>
    public static TheoryData<string, string> KnownValueClasses
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var (constantsClass, location) in KnownValueLocations)
                data.Add(constantsClass, location);
            return data;
        }
    }

    /// <summary>
    /// Each knownValues constant class and where upstream lists its values (see
    /// <see cref="KnownValuesAt"/>).
    /// </summary>
    private static readonly (string Class, string Location)[] KnownValueLocations =
    [
        ("ATProtoNet.Lexicon.App.Bsky.Actor.ActorStatus", "app.bsky.actor.status:status"),
        ("ATProtoNet.Lexicon.App.Bsky.Actor.VerificationStatus", "app.bsky.actor.defs#verificationState:verifiedStatus"),
        ("ATProtoNet.Lexicon.App.Bsky.AgeAssurance.AgeAssuranceAccess", "app.bsky.ageassurance.defs#access"),
        ("ATProtoNet.Lexicon.App.Bsky.AgeAssurance.AgeAssuranceStatus", "app.bsky.ageassurance.defs#status"),
        ("ATProtoNet.Lexicon.App.Bsky.Embed.VideoPresentation", "app.bsky.embed.video:presentation"),
        ("ATProtoNet.Lexicon.App.Bsky.Feed.FeedContentMode", "app.bsky.feed.defs#generatorView:contentMode"),
        ("ATProtoNet.Lexicon.App.Bsky.Feed.InteractionEvent", "app.bsky.feed.defs#interaction:event"),
        ("ATProtoNet.Lexicon.App.Bsky.Feed.PostSearchSort", "app.bsky.feed.searchPostsV2#params:sort"),
        ("ATProtoNet.Lexicon.App.Bsky.Feed.SearchQueryLanguage", "app.bsky.feed.searchPostsV2#params:queryLanguage"),
        ("ATProtoNet.Lexicon.App.Bsky.Graph.ListPurpose", "app.bsky.graph.defs#listPurpose"),
        ("ATProtoNet.Lexicon.App.Bsky.Labeler.LabelBlurs", "com.atproto.label.defs#labelValueDefinition:blurs"),
        ("ATProtoNet.Lexicon.App.Bsky.Labeler.LabelDefaultSetting", "com.atproto.label.defs#labelValueDefinition:defaultSetting"),
        ("ATProtoNet.Lexicon.App.Bsky.Labeler.LabelSeverity", "com.atproto.label.defs#labelValueDefinition:severity"),
        ("ATProtoNet.Lexicon.App.Bsky.Labeler.StandardLabelValues", "com.atproto.label.defs#labelValue"),
        ("ATProtoNet.Lexicon.App.Bsky.Notification.AllowedSubscribers", "app.bsky.notification.declaration:allowSubscriptions"),
        ("ATProtoNet.Lexicon.App.Bsky.Notification.NotificationInclude", "app.bsky.notification.defs#filterablePreference:include"),
        ("ATProtoNet.Lexicon.App.Bsky.Notification.NotificationReasons", "app.bsky.notification.listNotifications#notification:reason"),
        ("ATProtoNet.Lexicon.App.Bsky.Notification.PushPlatform", "app.bsky.notification.registerPush#input:platform"),
        ("ATProtoNet.Lexicon.App.Bsky.Unspecced.PostThreadSort", "app.bsky.unspecced.getPostThreadV2#params:sort"),
        ("ATProtoNet.Lexicon.App.Bsky.Video.JobFailureCode", "app.bsky.video.defs#jobStatus:failureCode"),
        ("ATProtoNet.Lexicon.App.Bsky.Video.JobState", "app.bsky.video.defs#jobStatus:state"),
        ("ATProtoNet.Lexicon.App.Bsky.Video.UploadState", "app.bsky.video.getUploadStatus#output:state"),
        ("ATProtoNet.Lexicon.Chat.Bsky.Actor.ChatAllowIncoming", "chat.bsky.actor.declaration:allowIncoming"),
        ("ATProtoNet.Lexicon.Chat.Bsky.Actor.ChatMemberRole", "chat.bsky.actor.defs#memberRole"),
        ("ATProtoNet.Lexicon.Chat.Bsky.Convo.ConvoKinds", "chat.bsky.convo.defs#convoKind"),
        ("ATProtoNet.Lexicon.Chat.Bsky.Convo.ConvoLockStatus", "chat.bsky.convo.defs#convoLockStatus"),
        ("ATProtoNet.Lexicon.Chat.Bsky.Convo.ConvoReadState", "chat.bsky.convo.listConvos#params:readState"),
        ("ATProtoNet.Lexicon.Chat.Bsky.Convo.ConvoStatus", "chat.bsky.convo.defs#convoStatus"),
        ("ATProtoNet.Lexicon.Chat.Bsky.Group.JoinLinkEnabledStatus", "chat.bsky.group.defs#linkEnabledStatus"),
        ("ATProtoNet.Lexicon.Chat.Bsky.Group.JoinRule", "chat.bsky.group.defs#joinRule"),
        ("ATProtoNet.Lexicon.Chat.Bsky.Group.RequestJoinStatus", "chat.bsky.group.requestJoin#output:status"),
        ("ATProtoNet.Lexicon.Chat.Bsky.Notification.ChatPreferenceInclude", "chat.bsky.notification.defs#chatPreference:include"),
        ("ATProtoNet.Lexicon.Com.AtProto.Moderation.ReportReasons", "com.atproto.moderation.defs#reasonType"),
        ("ATProtoNet.Lexicon.Org.Atgrp.GroupActions", "org.atgrp.internal.defs#action"),
        ("ATProtoNet.Lexicon.Org.Atgrp.GroupJoinPolicy", "org.atgrp.internal.defs#joinPolicy"),
        ("ATProtoNet.Lexicon.Org.Atgrp.GroupJoinStatus", "org.atgrp.requestJoin#output:status"),
        ("ATProtoNet.Lexicon.Com.AtProto.Sync.AccountHostingStatus", "com.atproto.sync.getRepoStatus#output:status"),
        ("ATProtoNet.Lexicon.Com.AtProto.Sync.HostStatus", "com.atproto.sync.defs#hostStatus"),
        ("ATProtoNet.Lexicon.Tools.Ozone.Hosting.AccountHistoryEventType", "tools.ozone.hosting.getAccountHistory#params:events"),
        ("ATProtoNet.Lexicon.Tools.Ozone.Moderation.ScheduledActionStatus", "tools.ozone.moderation.defs#scheduledActionView:status"),
        ("ATProtoNet.Lexicon.Tools.Ozone.Moderation.SubjectReviewState", "tools.ozone.moderation.defs#subjectReviewState"),
        ("ATProtoNet.Lexicon.Tools.Ozone.Report.ReportStatus", "tools.ozone.report.defs#reportView:status"),
        ("ATProtoNet.Lexicon.Tools.Ozone.Report.ReportSubjectType", "tools.ozone.report.queryReports#params:subjectType"),
        ("ATProtoNet.Lexicon.Tools.Ozone.Safelink.SafelinkActionType", "tools.ozone.safelink.defs#actionType"),
        ("ATProtoNet.Lexicon.Tools.Ozone.Safelink.SafelinkEventType", "tools.ozone.safelink.defs#eventType"),
        ("ATProtoNet.Lexicon.Tools.Ozone.Safelink.SafelinkPatternType", "tools.ozone.safelink.defs#patternType"),
        ("ATProtoNet.Lexicon.Tools.Ozone.Safelink.SafelinkReasonType", "tools.ozone.safelink.defs#reasonType"),
        ("ATProtoNet.Lexicon.Tools.Ozone.Setting.SettingScope", "tools.ozone.setting.defs#option:scope"),
        ("ATProtoNet.Lexicon.Tools.Ozone.Team.TeamMemberRole", "tools.ozone.team.defs#member:role"),
    ];
}
