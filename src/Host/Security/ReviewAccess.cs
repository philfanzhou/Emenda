using ServiceMantle.ApiKey;
using ServiceMantle.ApiKey.Http;

namespace Emenda.Host.Security;

/// <summary>Metadata on the private review endpoint. The legacy grant cannot be assigned by an operator.</summary>
internal sealed class ReviewAccess
{
    internal const string Legacy = "internal.legacy-pair";
    internal const string Product = "product.access";
    internal const string Extraction = "extraction.operate";
    internal static readonly ScopeCatalog Assignable = new([Product, Extraction, "review.read", "review.write",
        "review.tasks", "mistake.collect", "mistake.recrop", "mistake.sync"]);
    internal static readonly ScopeCatalog Catalog = new([.. Assignable.Names, Legacy]);

    internal static bool ValidCombination(IReadOnlyCollection<string> scopes) =>
        scopes.Contains(Product)
            ? scopes.All(scope => scope is Product or Extraction)
            : !scopes.Contains(Extraction);

    internal static string? Required(string operation) => operation switch
    {
        "context" or "list" or "page" or "admitted" => "review.read",
        "save" => "review.write",
        "admit" => "mistake.collect",
        "recrop" => "mistake.recrop",
        "sync" => "mistake.sync",
        "tasks" or "feedback" or "status" or "claim" or "renew" or "resolve" or "withdraw" or "feedback-context" => "review.tasks",
        _ => null
    };

    internal static bool Granted(HttpContext http, string scope) =>
        ApiKeyHandler.HasScope(http.User, scope);
}
