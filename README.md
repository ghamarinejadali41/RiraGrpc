# Rira Person gRPC API

A small ASP.NET Core gRPC service for managing people. The service uses EF Core and PostgreSQL, with a unique database index on Iranian national codes.

## Requirements

- .NET 9 SDK 9.0.310
- PostgreSQL 17 (or Docker Compose)
- `dotnet-ef` 9.x: `dotnet tool install --global dotnet-ef --version 9.*`
- [grpcurl](https://github.com/fullstorydev/grpcurl) for the examples

## Run

```sh
docker compose up -d
dotnet restore
dotnet ef database update --project Rira.Api
dotnet run --project Rira.Api --launch-profile http
```

The development database connection is in `Rira.Api/appsettings.json`. Override it with `ConnectionStrings__Database` or .NET user secrets outside local development; the Compose password is for local use only. The HTTP profile listens on `localhost:5151`. Configure TLS and credentials appropriately before deployment. The database is not migrated automatically. To create later migrations: `dotnet ef migrations add Name --project Rira.Api`.

## Requests

The examples use the local proto file, so server reflection is not required. Dates use Gregorian `YYYY-MM-DD`; national codes are ten ASCII digits including leading zeroes, with Iranian checksum validation. Names are trimmed and limited to 100 characters. Dates in the future (UTC) are rejected.

```sh
grpcurl -plaintext -import-path Rira.Api/Protos -proto person.proto -d '{"firstName":"Ali","lastName":"Ahmadi","nationalCode":"0013543415","birthDate":"1990-01-02"}' localhost:5151 rira.person.PersonService/Create
grpcurl -plaintext -import-path Rira.Api/Protos -proto person.proto -d '{"id":1}' localhost:5151 rira.person.PersonService/GetById
grpcurl -plaintext -import-path Rira.Api/Protos -proto person.proto -d '{}' localhost:5151 rira.person.PersonService/GetAll
grpcurl -plaintext -import-path Rira.Api/Protos -proto person.proto -d '{"id":1,"person":{"firstName":"Ali","lastName":"Updated","nationalCode":"0013543415","birthDate":"1990-01-02"}}' localhost:5151 rira.person.PersonService/Update
grpcurl -plaintext -import-path Rira.Api/Protos -proto person.proto -d '{"id":1}' localhost:5151 rira.person.PersonService/Delete
```

These JSON arguments use POSIX shell quoting; in PowerShell use appropriate escaping or grpcurl's `-d @` with JSON on standard input. Invalid input and IDs return `InvalidArgument`, missing records `NotFound`, duplicate national codes `AlreadyExists`, and database failures `Unavailable`. Requests pass their cancellation token to EF Core. `GetAll` returns all rows ordered by ID; it is intentionally unpaged for this exercise.

## Error contract

This application exposes gRPC, not a REST endpoint. Failed unary calls return a gRPC status and a Persian, client-safe status detail. Trailers contain `error-code` and `trace-id` plus `problem-details-bin`: UTF-8 JSON serialized as binary metadata. That JSON follows the ProblemDetails shape with `type`, `title`, `status` (the corresponding HTTP status, not the actual gRPC HTTP response status), `detail`, `code`, `traceId`, and, for validation, an `errors` object keyed by proto field name. Clients should parse the binary trailer and use the code for programmatic decisions. `trace-id` can be shared with support to find the server log.

Validation and missing records map to InvalidArgument and NotFound; duplicate national codes map to AlreadyExists, concurrency conflicts to Aborted, and deletion blocked by a foreign key to FailedPrecondition. Unauthenticated and PermissionDenied statuses are mapped safely if produced by a future authentication layer; this project does not configure authentication or authorization. Internal database and exception details are not sent to clients. Server logs include operation, entity, positive record ID, error code, trace ID, and exception/inner-exception types and stacks, but omit exception messages because they may contain sensitive values. Cancellation requested by the caller is propagated.

## Build and test

```sh
dotnet build
dotnet test
```

The tests use EF Core's in-memory provider for service behavior and simulate PostgreSQL constraint exceptions. Real PostgreSQL constraint behavior and concurrent writes require integration testing against PostgreSQL.

## Technology and references

ASP.NET Core supplies DI and hosts gRPC; Protocol Buffers defines the contract and generated serialization. EF Core and Npgsql keep database access direct and asynchronous, and PostgreSQL enforces uniqueness even across concurrent requests. xUnit exercises service scenarios. No repository or mediator layer is needed for this scope.

- [ASP.NET Core gRPC](https://learn.microsoft.com/aspnet/core/grpc/)
- [EF Core migrations](https://learn.microsoft.com/ef/core/managing-schemas/migrations/)
- [Npgsql EF Core provider](https://www.npgsql.org/efcore/)
- [PostgreSQL unique indexes](https://www.postgresql.org/docs/current/indexes-unique.html)
- [Protocol Buffers](https://protobuf.dev/)

Development assistance: OpenAI Codex was used to implement this exercise. Review and validation remain the responsibility of the submitting developer.
