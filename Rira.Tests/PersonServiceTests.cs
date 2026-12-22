using System.Text.Json;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Rira.Api.Data;
using Rira.Api.Exceptions;
using Rira.Api.Grpc;
using Rira.Api.Interceptors;
using Rira.Api.Services;

namespace Rira.Tests;

public class PersonServiceTests
{
    [Fact]
    public async Task Crud_Succeeds()
    {
        // Arrange
        using var db = CreateDb();
        var service = new PersonGrpcService(db);
        var context = new TestContext();
        var input = ValidPerson();

        // Act
        var created = await service.Create(input, context);
        var found = await service.GetById(new PersonId { Id = created.Id }, context);
        var all = await service.GetAll(new Empty(), context);
        input.LastName = "Updated";
        var updated = await service.Update(new UpdatePersonRequest { Id = created.Id, Person = input }, context);
        await service.Delete(new PersonId { Id = created.Id }, context);

        // Assert
        Assert.True(created.Id > 0);
        Assert.Equal("Ali", found.FirstName);
        Assert.Single(all.Persons);
        Assert.Equal("Updated", updated.LastName);
        Assert.Empty(db.Persons);
    }

    [Fact]
    public async Task InvalidFields_ReturnStructuredErrors()
    {
        // Arrange
        using var db = CreateDb();
        var service = new PersonGrpcService(db);
        var input = new PersonInput { FirstName = " ", LastName = " ", NationalCode = "bad", BirthDate = "bad" };

        // Act
        var error = await Assert.ThrowsAsync<RpcException>(() => Interceptor().UnaryServerHandler(input, new TestContext(), service.Create));

        // Assert
        var problem = Problem(error);
        Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
        Assert.Equal(400, problem.GetProperty("status").GetInt32());
        Assert.Equal("VALIDATION_ERROR", problem.GetProperty("code").GetString());
        var fields = problem.GetProperty("errors");
        foreach (var field in new[] { "first_name", "last_name", "national_code", "birth_date" })
            Assert.Matches(@"[\u0600-\u06FF]", fields.GetProperty(field)[0].GetString()!);
        Assert.Empty(db.Persons);
    }

    [Theory]
    [InlineData("GetById")]
    [InlineData("Update")]
    [InlineData("Delete")]
    public async Task MissingPerson_ReturnsNotFound(string operation)
    {
        // Arrange
        using var db = CreateDb();
        var service = new PersonGrpcService(db);
        var interceptor = Interceptor();
        var context = new TestContext(operation);

        // Act
        var error = await Assert.ThrowsAsync<RpcException>(() => operation switch
        {
            "Update" => interceptor.UnaryServerHandler(new UpdatePersonRequest { Id = 1, Person = ValidPerson() }, context, service.Update),
            "Delete" => interceptor.UnaryServerHandler(new PersonId { Id = 1 }, context, service.Delete),
            _ => interceptor.UnaryServerHandler(new PersonId { Id = 1 }, context, service.GetById)
        });

        // Assert
        Assert.Equal(StatusCode.NotFound, error.StatusCode);
        Assert.Equal("PERSON_NOT_FOUND", Problem(error).GetProperty("code").GetString());
    }

    [Fact]
    public async Task InvalidId_ReturnsFieldError()
    {
        // Arrange
        using var db = CreateDb();
        var service = new PersonGrpcService(db);
        var request = new PersonId();

        // Act
        var error = await Assert.ThrowsAsync<RpcException>(() => Interceptor().UnaryServerHandler(request, new TestContext(), service.GetById));

        // Assert
        Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
        Assert.True(Problem(error).GetProperty("errors").TryGetProperty("id", out _));
    }

    [Theory]
    [InlineData(StatusCode.Unauthenticated, 401, "UNAUTHORIZED")]
    [InlineData(StatusCode.PermissionDenied, 403, "FORBIDDEN")]
    [InlineData(StatusCode.FailedPrecondition, 409, "BUSINESS_RULE")]
    public async Task RpcErrors_KeepStatusWithoutExposingDetails(StatusCode status, int httpStatus, string code)
    {
        // Arrange
        var interceptor = Interceptor();
        var request = new PersonId { Id = 1 };

        // Act
        var error = await Assert.ThrowsAsync<RpcException>(() => interceptor.UnaryServerHandler<PersonId, PersonReply>(request, new TestContext(),
            (_, _) => throw new RpcException(new Status(status, "secret"))));

        // Assert
        Assert.Equal(status, error.StatusCode);
        Assert.DoesNotContain("secret", error.Status.Detail);
        Assert.Equal(httpStatus, Problem(error).GetProperty("status").GetInt32());
        Assert.Equal(code, Problem(error).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Concurrency_ReturnsConflict()
    {
        // Arrange
        var interceptor = Interceptor();

        // Act
        var error = await Assert.ThrowsAsync<RpcException>(() => interceptor.UnaryServerHandler<PersonId, PersonReply>(new PersonId { Id = 1 }, new TestContext("Update"),
            (_, _) => throw new DbUpdateConcurrencyException("secret")));

        // Assert
        Assert.Equal(StatusCode.Aborted, error.StatusCode);
        Assert.Equal("PERSON_CONCURRENCY_CONFLICT", Problem(error).GetProperty("code").GetString());
    }

    [Theory]
    [InlineData(PostgresErrorCodes.UniqueViolation, "IX_Persons_NationalCode", "Create", StatusCode.AlreadyExists, "PERSON_NATIONAL_CODE_CONFLICT")]
    [InlineData(PostgresErrorCodes.ForeignKeyViolation, "fk", "Delete", StatusCode.FailedPrecondition, "PERSON_IN_USE")]
    public async Task DatabaseConstraint_ReturnsSafeConflict(string sqlState, string constraint, string operation, StatusCode status, string code)
    {
        // Arrange
        var postgres = new PostgresException("secret", "ERROR", "ERROR", sqlState, constraintName: constraint);
        var interceptor = Interceptor();

        // Act
        var error = await Assert.ThrowsAsync<RpcException>(() => interceptor.UnaryServerHandler<PersonId, PersonReply>(new PersonId { Id = 1 }, new TestContext(operation),
            (_, _) => throw new DbUpdateException("secret", postgres)));

        // Assert
        Assert.Equal(status, error.StatusCode);
        Assert.Equal(code, Problem(error).GetProperty("code").GetString());
        Assert.DoesNotContain("secret", error.Status.Detail);
    }

    [Fact]
    public async Task UnexpectedError_IsSafeAndTraceable()
    {
        // Arrange
        var logger = new CaptureLogger();
        var interceptor = new ExceptionInterceptor(logger);

        // Act
        var error = await Assert.ThrowsAsync<RpcException>(() => interceptor.UnaryServerHandler<PersonId, PersonReply>(new PersonId { Id = 42 }, new TestContext("GetById"),
            (_, _) => throw new InvalidOperationException("secret-token", new Exception("secret-inner"))));

        // Assert
        var problem = Problem(error);
        var trace = problem.GetProperty("traceId").GetString();
        Assert.Equal(StatusCode.Internal, error.StatusCode);
        Assert.Equal("SYSTEM_ERROR", problem.GetProperty("code").GetString());
        Assert.Matches(@"[\u0600-\u06FF]", error.Status.Detail);
        Assert.Equal(trace, error.Trailers.GetValue("trace-id"));
        Assert.Contains(trace!, logger.Message);
        Assert.Contains("GetById", logger.Message);
        Assert.Contains("rira.person.PersonService", logger.Message);
        Assert.Equal(LogLevel.Error, logger.Level);
        Assert.Equal(1, logger.Count);
        Assert.Contains("42", logger.Message);
        Assert.DoesNotContain("secret", logger.Message);
        Assert.DoesNotContain("secret", error.Status.Detail);
    }

    [Fact]
    public async Task Validation_PreservesMultipleMessagesPerField()
    {
        // Arrange
        var interceptor = Interceptor();
        var validation = new ValidationException(new() { ["first_name"] = ["first", "second"], ["last_name"] = ["third"] });

        // Act
        var error = await Assert.ThrowsAsync<RpcException>(() => interceptor.UnaryServerHandler<PersonId, PersonReply>(new PersonId(), new TestContext(),
            (_, _) => throw validation));

        // Assert
        var fields = Problem(error).GetProperty("errors");
        Assert.Equal(2, fields.GetProperty("first_name").GetArrayLength());
        Assert.Equal("third", fields.GetProperty("last_name")[0].GetString());
    }

    [Fact]
    public async Task NestedDatabaseConflict_IsClassifiedAndLoggedOnce()
    {
        // Arrange
        var logger = new CaptureLogger();
        var interceptor = new ExceptionInterceptor(logger);
        var postgres = new PostgresException("password-secret", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation, constraintName: "IX_Persons_NationalCode");
        var exception = new DbUpdateException("outer-secret", new InvalidOperationException("middle-secret", postgres));

        // Act
        var error = await Assert.ThrowsAsync<RpcException>(() => interceptor.UnaryServerHandler<PersonId, PersonReply>(new PersonId { Id = 7 }, new TestContext("Create"),
            (_, _) => throw exception));

        // Assert
        Assert.Equal(StatusCode.AlreadyExists, error.StatusCode);
        Assert.Equal("PERSON_NATIONAL_CODE_CONFLICT", Problem(error).GetProperty("code").GetString());
        Assert.Equal(LogLevel.Warning, logger.Level);
        Assert.Equal(1, logger.Count);
        Assert.Contains("Npgsql.PostgresException", logger.Message);
        Assert.DoesNotContain("secret", logger.Message);
    }

    [Fact]
    public async Task UnknownDatabaseError_IsNotReportedAsUnavailable()
    {
        // Arrange
        var postgres = new PostgresException("secret", "ERROR", "ERROR", PostgresErrorCodes.SyntaxError);
        var interceptor = Interceptor();

        // Act
        var error = await Assert.ThrowsAsync<RpcException>(() => interceptor.UnaryServerHandler<PersonId, PersonReply>(new PersonId(), new TestContext(),
            (_, _) => throw new DbUpdateException("secret", postgres)));

        // Assert
        Assert.Equal(StatusCode.Internal, error.StatusCode);
        Assert.Equal("SYSTEM_ERROR", Problem(error).GetProperty("code").GetString());
    }

    [Fact]
    public async Task CriticalFailure_IsLoggedAtCriticalLevel()
    {
        // Arrange
        var logger = new CaptureLogger();
        var interceptor = new ExceptionInterceptor(logger);

        // Act
        var error = await Assert.ThrowsAsync<RpcException>(() => interceptor.UnaryServerHandler<PersonId, PersonReply>(new PersonId(), new TestContext(),
            (_, _) => throw new OutOfMemoryException("secret")));

        // Assert
        Assert.Equal(StatusCode.Internal, error.StatusCode);
        Assert.Equal(LogLevel.Critical, logger.Level);
        Assert.DoesNotContain("secret", logger.Message);
    }

    private static JsonElement Problem(RpcException error) =>
        JsonDocument.Parse(error.Trailers.GetValueBytes("problem-details-bin")!).RootElement.Clone();
    private static ExceptionInterceptor Interceptor() => new(NullLogger<ExceptionInterceptor>.Instance);
    private static PersonInput ValidPerson() => new() { FirstName = " Ali ", LastName = "Ahmadi", NationalCode = "0013543415", BirthDate = "1990-01-02" };
    private static PersonDbContext CreateDb() => new(new DbContextOptionsBuilder<PersonDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private sealed class CaptureLogger : ILogger<ExceptionInterceptor>
    {
        public string Message { get; private set; } = "";
        public LogLevel Level { get; private set; }
        public int Count { get; private set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Level = level;
            Count++;
            Message = formatter(state, exception);
        }
    }

    private sealed class TestContext(string method = "Create") : ServerCallContext
    {
        protected override string MethodCore => "/rira.person.PersonService/" + method;
        protected override string HostCore => "localhost";
        protected override string PeerCore => "test";
        protected override DateTime DeadlineCore => DateTime.MaxValue;
        protected override Metadata RequestHeadersCore => new();
        protected override CancellationToken CancellationTokenCore => CancellationToken.None;
        protected override Metadata ResponseTrailersCore { get; } = new();
        protected override Status StatusCore { get; set; }
        protected override WriteOptions? WriteOptionsCore { get; set; }
        protected override AuthContext AuthContextCore => null!;
        protected override ContextPropagationToken CreatePropagationTokenCore(ContextPropagationOptions? options) => throw new NotSupportedException();
        protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) => Task.CompletedTask;
    }
}
