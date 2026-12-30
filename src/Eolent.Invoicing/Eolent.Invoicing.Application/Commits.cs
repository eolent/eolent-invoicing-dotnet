using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Persistence;

namespace Eolent.Invoicing.Application;

/// <summary>The save of a use case of the module (PRD X4).</summary>
internal static class Commits
{
    /// <summary>The code of a request that lost a race past a uniqueness check.</summary>
    public const string Conflict = "Invoicing.Request.Conflict";

    /// <summary>
    /// Commits the unit of work. Every uniqueness check of the module reads before it writes, so two requests at once can both pass it: the unique index refuses the second one, which is answered with a conflict and not as an unexpected error. Nothing of the refused request was saved.
    /// </summary>
    public static async Task CommitCheckedAsync(this IUnitOfWork unit, CancellationToken cancellationToken)
    {
        try
        {
            await unit.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (UniqueViolationException)
        {
            throw EolentException.Of(Conflict, 409);
        }
    }
}
