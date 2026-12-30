using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Application;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Loading;

namespace Eolent.Invoicing.Load;

internal sealed class LoadMigrationGuard : IInvoicingMigrationGuard
{
    public Task RequireAsync(CancellationToken cancellationToken) => LoadScope.IsActive ? Task.CompletedTask : throw EolentException.Forbidden();
}
