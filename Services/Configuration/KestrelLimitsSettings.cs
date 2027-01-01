namespace Craft.Configuration;

/// <summary>
/// Kestrel request limits applied unconditionally at startup. These protect the small HTTP worker
/// pool from oversized bodies and connection floods independently of the request timeout.
/// </summary>
public class KestrelLimitsSettings
{
    /// <summary>Maximum request body size in megabytes. Default 100. Set to 0 for unlimited (not recommended).</summary>
    public int MaxRequestBodyMB { get; set; } = 100;

    /// <summary>
    /// Maximum body size in kilobytes for a request with no signed-in caller (the public, EasyAuth-excluded paths).
    /// Over it the request gets 413 before anything reads the body. Default 5120 (5 MB); 0 = only <see cref="MaxRequestBodyMB"/>.
    /// </summary>
    public int AnonymousMaxRequestBodyKB { get; set; } = 5120;

    /// <summary>
    /// Maximum concurrent TCP connections. Default 400: a request waiting for a worker holds no thread, so an open
    /// connection costs a few KB. Set to 0 or a negative value for unlimited (let the OS decide).
    /// </summary>
    public int MaxConcurrentConnections { get; set; } = 400;

    /// <summary>
    /// Connections kept free for the health probes (the health path and <c>/api/setup/health</c>). Every other
    /// request must fit in <see cref="MaxConcurrentConnections"/> minus this, so slow calls can never fill the cap
    /// and get a healthy instance's probe refused. Default 50. Ignored when the connection cap is unlimited.
    /// </summary>
    public int ReservedConnections { get; set; } = 50;

    /// <summary>
    /// Requests app-only API clients may have open at once, all clients combined, so they can never take the
    /// connections the UI needs. Over it a request gets an immediate 429 with Retry-After. Default 200, which leaves
    /// the UI at least 150 under the default cap; 0 = no separate API cap.
    /// </summary>
    public int ApiConnections { get; set; } = 200;
}
