namespace Reeve.Api.IntegrationTests.IdleHome;

internal static class IdleStatements
{
    private static readonly IReadOnlyList<Known> All =
    [
        new("update_i_am_alive_time", 320, "every silo of the backend and of a pool says each 5 s that it lives, and a backend a second time over its own connection"),
        new("FROM OrleansMembershipVersionTable", 640, "every silo looks each 5 s for a silo that fell silent, and every backend each 2 s for the silos of a pool"),
        new("FROM OrleansRemindersTable", 100, "every backend looks each 5 min for the reminders of its ranges, one statement for each range"),
        new("FROM integration.plugin_pools AS p WHERE p.token_hash", 170, "a pool proves its token with each alive time and each look"),
        new("FROM core.alert_delivery_outbox", 130, "every backend looks each 5 s for a notification to send"),
        new("FROM core.workload_applications AS w ORDER BY", 6, "a plugin pool follows the build of the backend, looked at each minute"),
        new("FROM core.workload_application_releases", 6, "a plugin pool follows the build of the backend, looked at each minute"),
        new("FROM core.workload_applications AS w WHERE w.type_id", 90, "every backend looks each 10 s for the media plane and each 30 s for the Matter bridge"),
        new("a.kind = ANY", 72, "the health check and the pools compare their alerts each 30 s"),
        new("AND a.active", 48, "every backend reads each 30 s the open alerts that its peers may have opened or closed"),
        new("FROM core.alerts AS a", 10, "old alerts are deleted, looked at each minute"),
        new("FROM core.alert_suppressions", 6, "an alert put to sleep wakes up after its time, looked at each minute"),
        new("FROM integration.plugin_operations AS p WHERE p.finished_utc IS NULL ORDER BY", 16, "the operation of a stopped backend is ended, looked at each 15 s"),
        new("p.update_restore_point_json IS NOT NULL", 16, "an update without an operation is looked for each 15 s"),
        new("FROM workloads.workload_update_intents", 16, "an ended update of a workload is looked for each 15 s"),
        new("FROM core.runtime_settings", 16, "the declared signing keys are compared each 15 s"),
        new("FROM integration.trusted_signing_keys", 16, "the declared signing keys are compared each 15 s"),
        new("FROM integration.plugin_instances AS p", 38, "the start orders of a pool and the health check look each 30 s"),
        new("FROM integration.plugin_pool_assignments", 24, "the start orders of a pool are compared each 30 s"),
        new("FROM integration.plugin_installations", 28, "the start orders of a pool are compared each 30 s"),
        new("FROM integration.plugin_grants", 24, "the start orders of a pool are compared each 30 s"),
        new("FROM integration.plugin_pools AS p", 32, "the start orders of a pool and the health check look each 30 s"),
        new("w.applied_spec_hash", 24, "the health check looks each 30 s for a workload that failed"),
        new("FROM workloads.retained_volumes", 12, "the health check looks each 30 s for volumes nobody uses"),
        new("core.device_model_jobs", 36, "the jobs of a changed device model are looked for each 30 s"),
        new("FROM core.device_model_findings", 6, "alerts about devices are compared each minute"),
        new("FROM automation.", 24, "alerts about automations, scenes and workflows are compared each minute"),
        new("FROM dashboard.shared_dashboards", 6, "alerts about dashboards are compared each minute"),
        new("integration.onboarding_sessions", 24, "an onboarding a person left open ends, looked at each minute"),
        new("core.device_command_logs", 12, "a command nobody answered ends and old ones are deleted, looked at each minute"),
        new("FROM core.object_storage_migration", 6, "a move of the object storage goes on, looked at each minute"),
        new("FROM integration.resource_indexes", 6, "an index is due for a sync, looked at each minute"),
        new("FROM integration.plugin_repositories", 6, "a repository is due for a sync, looked at each minute"),
        new("FROM blueprints.blueprint_repositories", 6, "a repository is due for a sync, looked at each minute"),
        new("FROM widgets.widget_repositories", 6, "a repository is due for a sync, looked at each minute"),
    ];

    public static IReadOnlyList<string> Unexpected(IReadOnlyList<CountedStatement> statements)
    {
        var byKnown = statements.ToLookup(statement => All.FirstOrDefault(known => known.Covers(statement)));
        var unlisted = byKnown[null]
            .Where(statement => statement.Calls > 1)
            .Select(statement => $"not listed, {statement.Calls} times: {statement.Text}");
        var tooOften = All
            .Select(known => (Known: known, Calls: byKnown[known].Sum(statement => statement.Calls)))
            .Where(counted => counted.Calls > counted.Known.AtMost)
            .Select(counted => $"{counted.Calls} times instead of at most {counted.Known.AtMost} ({counted.Known.Why}): {counted.Known.Part}");
        return [.. unlisted, .. tooOften];
    }

    private sealed record Known(string Part, int AtMost, string Why)
    {
        public bool Covers(CountedStatement statement) => statement.Text.Contains(Part, StringComparison.OrdinalIgnoreCase);
    }
}
