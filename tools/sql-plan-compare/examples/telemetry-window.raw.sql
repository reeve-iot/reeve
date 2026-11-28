SELECT "RecordedAtUtc", "Id", "NumericValue" FROM telemetry.device_telemetry
WHERE logical_device_id = $1 AND "MetricName" = $2
  AND "NumericValue" IS NOT NULL AND "RecordedAtUtc" >= $3 AND "RecordedAtUtc" < $4
ORDER BY "RecordedAtUtc", "Id"
LIMIT $5
