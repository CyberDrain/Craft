namespace Craft.Configuration;

/// <summary>
/// Request coalescing: a GET <c>List*</c> read that repeats one already running for the same caller waits for
/// that run's result instead of running again.
/// </summary>
public class CoalescingSettings
{
    /// <summary>
    /// Off by default. Overridable via the CRAFT_REQUEST_COALESCING environment variable (true/false), which
    /// takes precedence.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>Endpoints never coalesced. Case-insensitive; <c>*</c> matches any run of characters.</summary>
    public List<string> ExcludedEndpoints { get; set; } = new();
}
