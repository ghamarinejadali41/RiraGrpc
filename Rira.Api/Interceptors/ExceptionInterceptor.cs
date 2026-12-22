using System.Diagnostics;
using System.Text.Json;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Rira.Api.Exceptions;
using Rira.Api.Grpc;

namespace Rira.Api.Interceptors;

public sealed class ExceptionInterceptor(ILogger<ExceptionInterceptor> logger) : Interceptor
{
    public override async Task<TResponse> UnaryServerHandler<TRequest, TResponse>(
        TRequest request, ServerCallContext context, UnaryServerMethod<TRequest, TResponse> continuation)
    {
        try
        {
            return await continuation(request, context);
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var methodParts = context.Method.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var operation = methodParts.LastOrDefault() ?? "unknown";
            var service = methodParts.Length > 1 ? methodParts[^2] : "unknown";
            var (status, httpStatus, code, message) = Classify(ex, operation);
            var traceId = Activity.Current?.TraceId.ToString() ?? Guid.NewGuid().ToString("N");
            int? personId = request switch
            {
                PersonId { Id: > 0 } id => id.Id,
                UpdatePersonRequest { Id: > 0 } update => update.Id,
                _ => null
            };

            // Exception messages can contain SQL parameters or secrets. Record types and stacks only.
            var level = ex is OutOfMemoryException or AccessViolationException
                ? LogLevel.Critical
                : httpStatus >= 500 ? LogLevel.Error : LogLevel.Warning;
            logger.Log(level,
                "gRPC failure Service={Service} Method={Method} Operation={Operation} Entity={Entity} RecordId={RecordId} ErrorCode={ErrorCode} TraceId={TraceId} ExceptionType={ExceptionType} StackTrace={StackTrace} InnerExceptions={InnerExceptions}",
                service, operation, operation, "Person", personId, code, traceId, ex.GetType().FullName, ex.StackTrace,
                InnerExceptionStacks(ex));

            var problem = new ProblemDetails
            {
                Type = $"https://rira.local/problems/{code.ToLowerInvariant().Replace('_', '-')}",
                Title = message,
                Status = httpStatus,
                Detail = message
            };
            problem.Extensions["code"] = code;
            problem.Extensions["traceId"] = traceId;
            if (ex is ValidationException validation)
                problem.Extensions["errors"] = validation.Errors;

            var trailers = new Metadata
            {
                { "problem-details-bin", JsonSerializer.SerializeToUtf8Bytes(problem) },
                { "trace-id", traceId },
                { "error-code", code }
            };
            throw new RpcException(new Status(status, message), trailers);
        }
    }

    private static (StatusCode Status, int HttpStatus, string Code, string Message) Classify(Exception ex, string operation)
    {
        if (ex is ValidationException)
            return (StatusCode.InvalidArgument, 400, "VALIDATION_ERROR", "اطلاعات واردشده معتبر نیست؛ لطفاً موارد مشخص‌شده را اصلاح کنید.");
        if (ex is NotFoundException)
            return (StatusCode.NotFound, 404, "PERSON_NOT_FOUND", "اطلاعات شخص موردنظر یافت نشد؛ شناسه را بررسی کنید.");
        if (ex is DbUpdateConcurrencyException)
            return (StatusCode.Aborted, 409, "PERSON_CONCURRENCY_CONFLICT", "اطلاعات شخص هم‌زمان تغییر کرده یا حذف شده است؛ اطلاعات را به‌روزرسانی و دوباره تلاش کنید.");
        var databaseError = ex;
        if (ex is DbUpdateException)
        {
            for (var inner = ex.InnerException; inner is not null; inner = inner.InnerException)
            {
                if (inner is NpgsqlException)
                {
                    databaseError = inner;
                    break;
                }
            }
        }
        var postgres = databaseError as PostgresException;
        if (postgres is { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "IX_Persons_NationalCode" })
            return (StatusCode.AlreadyExists, 409, "PERSON_NATIONAL_CODE_CONFLICT", "شخصی با این کد ملی قبلاً ثبت شده است؛ کد ملی را بررسی کنید.");
        if (operation == "Delete" && postgres is { SqlState: PostgresErrorCodes.ForeignKeyViolation })
            return (StatusCode.FailedPrecondition, 409, "PERSON_IN_USE", "امکان حذف این شخص وجود ندارد؛ زیرا در اطلاعات دیگری استفاده شده است.");
        if (databaseError is NpgsqlException { IsTransient: true })
            return (StatusCode.Unavailable, 503, "DATABASE_UNAVAILABLE", "در دسترسی به اطلاعات مشکلی پیش آمده است؛ لطفاً دوباره تلاش کنید.");
        if (ex is RpcException rpc)
            return rpc.StatusCode switch
            {
                StatusCode.InvalidArgument => (StatusCode.InvalidArgument, 400, "INVALID_ARGUMENT", "اطلاعات واردشده معتبر نیست؛ لطفاً آن را بررسی کنید."),
                StatusCode.NotFound => (StatusCode.NotFound, 404, "NOT_FOUND", "اطلاعات موردنظر یافت نشد؛ شناسه را بررسی کنید."),
                StatusCode.AlreadyExists => (StatusCode.AlreadyExists, 409, "CONFLICT", "اطلاعات تکراری است یا هم‌زمان تغییر کرده است؛ اطلاعات را بررسی و دوباره تلاش کنید."),
                StatusCode.Aborted => (StatusCode.Aborted, 409, "CONFLICT", "اطلاعات تکراری است یا هم‌زمان تغییر کرده است؛ اطلاعات را بررسی و دوباره تلاش کنید."),
                StatusCode.FailedPrecondition => (StatusCode.FailedPrecondition, 409, "BUSINESS_RULE", "انجام این عملیات در وضعیت فعلی امکان‌پذیر نیست."),
                StatusCode.Unauthenticated => (StatusCode.Unauthenticated, 401, "UNAUTHORIZED", "برای انجام این عملیات ابتدا وارد حساب خود شوید."),
                StatusCode.PermissionDenied => (StatusCode.PermissionDenied, 403, "FORBIDDEN", "شما مجوز انجام این عملیات را ندارید."),
                StatusCode.Unavailable => (StatusCode.Unavailable, 503, "SERVICE_UNAVAILABLE", "سرویس موقتاً در دسترس نیست؛ لطفاً دوباره تلاش کنید."),
                StatusCode.DeadlineExceeded => (StatusCode.DeadlineExceeded, 504, "DEADLINE_EXCEEDED", "زمان انجام عملیات به پایان رسید؛ لطفاً دوباره تلاش کنید."),
                StatusCode.Cancelled => (StatusCode.Cancelled, 499, "CANCELLED", "عملیات لغو شد."),
                _ => (rpc.StatusCode, 500, "SYSTEM_ERROR", "در انجام عملیات مشکلی پیش آمده است؛ لطفاً مجدداً تلاش کنید.")
            };
        return (StatusCode.Internal, 500, "SYSTEM_ERROR", "در انجام عملیات مشکلی پیش آمده است؛ لطفاً مجدداً تلاش کنید.");
    }

    private static string[] InnerExceptionStacks(Exception ex)
    {
        var result = new List<string>();
        for (var inner = ex.InnerException; inner is not null; inner = inner.InnerException)
            result.Add($"{inner.GetType().FullName}: {inner.StackTrace}");
        return result.ToArray();
    }
}
