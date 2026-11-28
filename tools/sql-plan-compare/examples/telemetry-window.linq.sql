SELECT d."RecordedAtUtc", d."Id", d."NumericValue"
FROM telemetry.device_telemetry AS d
WHERE d.logical_device_id = @device AND d."MetricName" = @metric AND d."NumericValue" IS NOT NULL AND d."RecordedAtUtc" >= @from AND d."RecordedAtUtc" < @to
ORDER BY d."RecordedAtUtc", d."Id"
LIMIT @p