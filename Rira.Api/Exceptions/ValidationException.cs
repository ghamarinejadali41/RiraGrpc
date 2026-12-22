namespace Rira.Api.Exceptions;

public sealed class ValidationException(Dictionary<string, string[]> errors) : Exception
{
    public IReadOnlyDictionary<string, string[]> Errors { get; } = errors;
}

public sealed class NotFoundException : Exception;
