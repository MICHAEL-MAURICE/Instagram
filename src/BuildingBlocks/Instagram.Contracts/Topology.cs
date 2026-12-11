namespace Instagram.Contracts;

/// <summary>Names of exchanges and queues. Centralised so producers and consumers cannot drift apart.</summary>
public static class Topology
{
    public const string EventsExchange = "instagram.events";

    public static class Queues
    {
        public const string MediaProcessing = "media.processing";
        public const string SocialMediaEvents = "social.media-events";
        public const string SocialUserEvents = "social.user-events";
        public const string FanOutCoordinator = "fanout.coordinator";
        public const string FanOutBatches = "fanout.batches";
        public const string FanOutGraph = "fanout.graph";
        public const string FeedCacheInvalidation = "feed.invalidation";
        public const string Notifications = "notifications.delivery";
        public const string MaintenanceDeletion = "maintenance.deletion";
        public const string MaintenanceRewarm = "maintenance.rewarm";
        public const string MaintenanceReplication = "maintenance.replication";
        public const string RankingFeatures = "ranking.features";
        public const string Analytics = "analytics.engagement";
    }
}
