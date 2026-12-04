using Microsoft.AspNetCore.Identity;

namespace AuditNode.Infrastructure.Identity;

/// <summary>
/// Application identity, kept in Infrastructure because it inherits the ASP.NET
/// Identity framework type. Domain stays persistence- and framework-agnostic;
/// catalog tables reference a user only through the string <c>OwnerUserId</c>.
/// </summary>
public class AppUser : IdentityUser
{
    public AppUser()
    {
        // Default IdentityUser leaves Id null until the store assigns it. AuditNode
        // needs a stable owner key from the moment the object exists.
        Id = Guid.NewGuid().ToString();
    }

    /// <summary>
    /// Administrative disablement.
    ///
    /// This used to be encoded as a <see cref="IdentityUser.LockoutEnd"/> set a century ahead,
    /// which overloaded a field the framework also uses for brute-force throttling: an account
    /// disabled by an administrator and an account locked out by failed attempts were
    /// indistinguishable, and re-enabling one erased the other's state. A separate column keeps
    /// the two meanings apart.
    /// </summary>
    public bool IsDisabled { get; set; }
}
