using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Files.Contracts;
using Eolent.Invoicing.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Eolent.Invoicing.Pdf;

/// <summary>What a deployment sets for the PDF of documents.</summary>
public sealed class InvoicingPdfOptions
{
    /// <summary>
    /// TrueType or OpenType font files used, in this order, for characters that Noto Sans does not have (for example Japanese or Chinese). A relative path is taken from the content root of the application. The
    /// configuration key <c>Invoicing:Pdf:FontFiles</c> (an array) adds to it.
    /// </summary>
    public IList<string> FontFiles { get; } = [];
}

/// <summary>Adds the PDF of invoices and credit notes to an application.</summary>
public static class InvoicingPdfServiceCollectionExtensions
{
    /// <summary>
    /// Makes <c>GET /api/v1/invoices/{invoiceId}/pdf</c> and <c>GET /api/v1/credit-notes/{creditNoteId}/pdf</c> answer with a PDF (PRD PD1, PD2). The fonts and the native library are loaded when the application
    /// starts, so a missing font file or native asset fails the start, not the first download.
    /// </summary>
    public static IServiceCollection AddEolentInvoicingPdf(this IServiceCollection services, Action<InvoicingPdfOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (configure is not null)
        {
            services.Configure(configure);
        }

        // The PDF of an issued document is stored (PRD IS3); the start fails without the files module, not the first confirmation.
        services.AddOptions<InvoicingPdfOptions>();
        services.TryAddSingleton<IInvoicePdfRenderer>(static provider =>
        {
            var configured = provider.GetService<IConfiguration>()?.GetSection("Invoicing:Pdf:FontFiles").GetChildren().Select(static c => c.Value) ?? [];
            var files = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<InvoicingPdfOptions>>().Value.FontFiles
                .Concat(configured.Where(static f => !string.IsNullOrWhiteSpace(f)).Select(static f => f!));
            var root = provider.GetService<IHostEnvironment>()?.ContentRootPath ?? AppContext.BaseDirectory;
            return new SkiaInvoicePdfRenderer(files.Select(f => System.IO.Path.GetFullPath(f, root)).ToList());
        });
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, LoadAtStart>());
        return services;
    }

    private sealed class LoadAtStart(IServiceProvider services) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            services.GetRequiredService<IInvoicePdfRenderer>();
            if (!services.GetRequiredService<IServiceProviderIsService>().IsService(typeof(IRecordFiles)))
            {
                throw new InvalidOperationException("Eolent.Invoicing.Pdf stores the PDF of every issued document: add the files module (new FilesModule(...)) to the application.");
            }

            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
