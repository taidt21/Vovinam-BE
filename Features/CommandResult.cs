namespace VovinamApi.Services;

// Lỗi nghiệp vụ dự kiến. Ngoại lệ hệ thống vẫn đi qua middleware chung.
internal enum CommandError { Invalid, Missing, Conflict }

internal sealed record CommandResult<T> where T : notnull
{
    internal T? Value { get; }
    internal CommandError? Error { get; }
    internal string? Message { get; }

    private CommandResult(T value) => Value = value;
    private CommandResult(CommandError error, string? message) => (Error, Message) = (error, message);

    internal static CommandResult<T> Success(T value) => new(value);
    internal static CommandResult<T> Invalid(string message) => new(CommandError.Invalid, message);
    internal static CommandResult<T> Missing() => new(CommandError.Missing, null);
    internal static CommandResult<T> Conflict(string message) => new(CommandError.Conflict, message);
}
