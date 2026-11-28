namespace Foragent.Capabilities;

/// <summary>
/// What a capability returns: either a typed value or a caller-facing error
/// (bad input, unknown credential, form not found). Expected per-request
/// problems are errors, not exceptions; transports map <see cref="IsError"/>
/// to their own error shape (MCP: <c>CallToolResult.IsError</c>).
/// </summary>
public sealed record CapabilityOutcome<T> where T : class
{
    private CapabilityOutcome(T? value, string? error)
    {
        Value = value;
        Error = error;
    }

    public T? Value { get; }

    public string? Error { get; }

    public bool IsError => Error is not null;

    public static CapabilityOutcome<T> Ok(T value) => new(value ?? throw new ArgumentNullException(nameof(value)), null);

    public static CapabilityOutcome<T> Fail(string error) => new(null, error);

    public static implicit operator CapabilityOutcome<T>(T value) => Ok(value);
}
