# Automations and integrations

## Create a workflow

Open **Automations → New automation**. Set a clear report instruction, enable the rule, and choose Manual, Scheduled or Event. Any enabled rule can also run manually. Set a timeout in seconds and up to three retries for transient admission failures. The MVP runs report-producing workflows on the restricted Hermes profile.

A scheduled rule accepts five cron fields. For example, `30 8 * * 1` runs Mondays at 8:30 am in Australia/Sydney. `0 9 1 * *` runs at 9:00 am on the first day of every month. ORION owns these schedules.

An event rule matches exact normalized source and type. For example, `orion.local` and `test` match the dashboard's built-in test submission.

## Send events from a local producer

Send `POST /api/events/ingest` with `Content-Type: application/json` and `Authorization: Bearer <Orion__EventKey>`. The producer should reuse the same external ID when retrying a delivery. The payload must be a JSON object of at most 32,768 characters.

```json
{
  "source": "orion.local",
  "type": "test",
  "externalId": "my-test-event-001",
  "timestamp": "2026-11-25T00:00:00Z",
  "payload": {
    "check": "event delivery"
  }
}
```

The API responds with 202 for a newly processed event and 200 for a duplicate. Its JSON response includes the stored event ID and execution IDs. An event without a match is still recorded. The timestamp is informational and stored in UTC. The server also records its own receipt and processing times.

## Add a producer or tool

- A future GitHub relay should verify the GitHub delivery signature, then map the event name and `X-GitHub-Delivery` ID into the ORION envelope. The private ORION endpoint uses its own event key.
- A local file watcher or email reader can map its own stable delivery identifiers into the same schema. Keep integration credentials on the producer.
- Event payloads stay out of agent instructions. To add data to an agent task, implement a narrow trusted mapping in the backend that validates allowed fields, sizes and types first.
- To extend the tool surface, review the tool's actual capabilities, implement constrained inputs and least-privilege credentials, and update the managed Hermes profile and ORION inventory verification together. The current profile exposes only the GitHub activity lookup.
