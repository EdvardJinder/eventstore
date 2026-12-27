# EventStoreCore.SDK

Refit client contracts for the HTTP admin API exposed by
`EventStoreCore.Endpoints`.

```csharp
services.AddEventStoreEndpointsClient(client =>
{
    client.BaseAddress = new Uri("https://service.example/api/eventstore/admin/");
});
```

The application owns authentication headers, resilience policies, and base
address configuration. Tenant-scoped operations use the same optional tenant ID
query parameter as the server endpoints. This registration configures both
clients with the same HTTP handlers and base address.

- `IEventStoreEndpointsClient` keeps the 1.0.1 projection and subscription
  methods. Lookups return nullable DTOs. With the default Refit settings, an
  HTTP 404 throws `ApiException`.
- `IEventStoreAdminClient` extends this contract with HTTP response lookups
  and entity-outbox management. Use the response methods to inspect a 404
  without catching an exception.

```csharp
var admin = serviceProvider.GetRequiredService<IEventStoreAdminClient>();
using var response = await admin.GetProjectionResponseAsync("orders", ct);
if (response.IsSuccessful)
{
    Console.WriteLine(response.Content?.ProjectionName);
}
```

For code using the preview SDK's `ApiResponse<T>` lookups, inject
`IEventStoreAdminClient` and replace the `Async` suffix with `ResponseAsync`.
For example, use `GetProjectionForTenantResponseAsync` for tenant lookups.
Entity-outbox operations keep their method names on this client.
