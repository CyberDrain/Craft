namespace Craft.Configuration;

/// <summary>
/// Authentication settings. The host supports Azure AD OIDC out of the box.
/// </summary>
public class AuthSettings
{
    /// <summary>Session cookie name.</summary>
    public string CookieName { get; set; } = "craft-session";

    /// <summary>
    /// Azure Table name for user authorization (UPN → roles).
    /// Override via Auth__UserTableName env var or in appsettings.
    /// Sanitized at runtime (alphanumeric only, 3-63 chars).
    /// </summary>
    public string UserTableName { get; set; } = "allowedUsers";

    /// <summary>
    /// Storage connection string for the allowedUsers table.
    /// If empty, falls back to AzureWebJobsStorage (same storage as the rest of the app).
    /// Set this to isolate the user table in a separate storage account.
    /// </summary>
    public string UserStorageConnection { get; set; } = "";

    /// <summary>
    /// Azure Table of tenants whose Entra app-role assignments are trusted: PartitionKey = tenant id,
    /// RowKey = a role that tenant may grant. A signed-in user's <c>roles</c> claim is honoured only for
    /// roles listed under the token's own <c>tid</c>, so a tenant that consents a multi-tenant app cannot
    /// grant itself roles it was never given. A matching role authorises the user without an allowedUsers
    /// row. Empty (default) disables app-role authorisation. Shares the allowedUsers storage and cache TTL.
    /// </summary>
    public string AppRoleTableName { get; set; } = "";

    /// <summary>
    /// Roles assigned to the dev-mode auto-login principal.
    /// Default: empty — set via appsettings (e.g. ["superadmin", "authenticated", "anonymous"]).
    /// Do NOT set defaults here — .NET config binding appends to list initializers, causing duplicates.
    /// </summary>
    public List<string> DevRoles { get; set; } = [];

    /// <summary>User ID for the dev-mode auto-login principal.</summary>
    public string DevUserId { get; set; } = "00000000-0000-0000-0000-000000000000";

    /// <summary>User details (UPN/email) for the dev-mode auto-login principal.</summary>
    public string DevUserDetails { get; set; } = "developer@localhost";

    /// <summary>Identity provider reported for the dev-mode auto-login principal (aad, github, …).</summary>
    public string DevIdentityProvider { get; set; } = "aad";

    /// <summary>
    /// PowerShell function name dispatched for /api/me. If empty, the literal "me"
    /// is used as the endpoint name. The PS function (or its MeEndpointHandler wrapper)
    /// owns the response shape — /api/me passes status code and body through unchanged.
    /// </summary>
    public string MeEndpointFunction { get; set; } = "";

    /// <summary>
    /// Optional wrapper PowerShell function invoked for /api/me instead of MeEndpointFunction
    /// directly. When set, this handler is called with the standard Request/TriggerMetadata
    /// parameters and is expected to dispatch internally based on Request.Params.CIPPEndpoint
    /// (which is set to MeEndpointFunction).
    /// When empty (default), MeEndpointFunction is invoked directly.
    /// Example (CIPP): "New-CippCoreRequest" with MeEndpointFunction = "me".
    /// </summary>
    public string MeEndpointHandler { get; set; } = "";

    /// <summary>
    /// When true, any user who authenticates against the configured AAD tenant
    /// is allowed in — even if they are not in the allowedUsers table.
    /// Users not in the table get ["authenticated", "anonymous"] as default roles.
    /// The hosted app (e.g. CIPP) can then do its own role resolution (e.g. via Entra group mapping).
    /// When false, only users explicitly listed in the allowedUsers table can log in.
    /// Override via Auth__AllowAllTenantUsers env var.
    /// </summary>
    public bool AllowAllTenantUsers { get; set; } = true;

    /// <summary>
    /// The request header Craft takes the caller's identity from. Default <c>x-ms-client-principal</c>: the principal
    /// App Service EasyAuth injects, and the only identity header trusted unless this is changed. Any other value
    /// names a header carrying a JWT that an authenticating reverse proxy (oauth2-proxy and the like) validated and
    /// set, e.g. <c>Authorization</c>: Craft builds the principal from its claims and drops caller-supplied
    /// <c>x-ms-client-principal*</c> headers. Craft does not check the token's signature, so, as behind EasyAuth, it must
    /// be reachable only through that proxy.
    /// </summary>
    public string IdentityHeader { get; set; } = EasyAuthPrincipalHeader;

    /// <summary>
    /// With a JWT <see cref="IdentityHeader"/>, where <c>/.auth/logout</c> sends the browser: the proxy's sign-out URL,
    /// with <c>{0}</c> replaced by the escaped local path to return to. Default: oauth2-proxy's.
    /// </summary>
    public string SignOutUrl { get; set; } = "/oauth2/sign_out?rd={0}";

    /// <summary>Whether the identity comes from a proxy-validated JWT rather than an EasyAuth principal.</summary>
    public bool IdentityFromJwt =>
        !string.IsNullOrEmpty(IdentityHeader) && !string.Equals(IdentityHeader, EasyAuthPrincipalHeader, StringComparison.OrdinalIgnoreCase);

    private const string EasyAuthPrincipalHeader = "x-ms-client-principal";
}
