namespace RenderServer.Domain.Exceptions;

public sealed class DomainConflictException(string message) : Exception(message);

public sealed class DomainValidationException : Exception
{
    public IReadOnlyList<string> Details { get; }

    public DomainValidationException(string message, IReadOnlyList<string>? details = null)
        : base(message)
    {
        Details = details ?? [];
    }
}

public sealed class DomainNotFoundException(string message) : Exception(message);

public sealed class PayloadTooLargeException(string message) : Exception(message);
