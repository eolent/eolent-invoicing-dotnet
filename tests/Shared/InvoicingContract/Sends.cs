using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Api;
using Eolent.Invoicing.Application;
using Eolent.Invoicing.Domain;
using Eolent.Invoicing.Pdf;
using Eolent.Kernel.AspNetCore;
using Eolent.Kernel.Data;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Outbox;
using Eolent.Kernel.Persistence;
using Eolent.Kernel.Settings;
using Eolent.Kernel.Tenants;
using Eolent.Mail.Application;
using Eolent.Mail.Domain;
using Eolent.Mail.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace Eolent.Invoicing.DataContract;

/// <summary>
/// PRD PD3 to PD5 on a real database, with the mail module and its dispatcher: the message, its trace and the outcome. The transport is a fake that records what it is given, as a mail catcher would.
/// </summary>
public abstract partial class InvoicingDataContract
{
    private sealed class Catcher : IMailTransport
    {
        public ConcurrentQueue<OutgoingMail> Received { get; } = new();

        public MailSendResult Answer { get; set; } = MailSendResult.Ok;

        public Task<MailSendResult> SendAsync(OutgoingMail mail, SmtpSettings smtp, CancellationToken cancellationToken)
        {
            Received.Enqueue(mail);
            return Task.FromResult(Answer);
        }
    }

    private sealed class Testing : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";

        public string ApplicationName { get; set; } = "invoicing-contract";

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class FailingSave : SaveChangesInterceptor
    {
        public bool On { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
            => On ? throw new TimeoutException("the database did not answer") : ValueTask.FromResult(result);
    }

    private async Task<ServiceProvider> MailHostAsync(Catcher catcher, IInterceptor? interceptor = null)
    {
        var database = Guid.NewGuid().ToString();
        var host = Host(database, interceptor, services =>
        {
            services.AddSingleton<IHostEnvironment>(new Testing());
            services.AddSingleton<IMailTransport>(catcher);
            services.AddSingleton<ISettingStore, InMemorySettingStore>();
            services.AddEolentSettings();
            services.AddEolentDataProtection(new EolentDataProtectionOptions { ApplicationName = "invoicing-contract", KeysPath = Path.Combine(Path.GetTempPath(), "eolent-invoicing-contract-" + database) });
            services.AddEolentOutbox();
            services.AddEolentAudit();
            services.AddEolentInvoicingPdf();
        }, mail: true);
        await using var scope = host.CreateAsyncScope();
        var settings = scope.ServiceProvider.GetRequiredService<ISettings>();
        await settings.SetAsync(MailSettings.Host, SettingLevel.Global, "smtp.test");
        await settings.SetAsync(MailSettings.SenderAddress, SettingLevel.Global, "noreply@example.com");
        return host;
    }

    private static async Task<InvoiceSend> SendAsync(ServiceProvider host, Guid invoice, params string[] recipients)
    {
        await using var scope = host.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var document = await services.GetRequiredService<InvoiceService>().GetRequiredAsync(invoice, CancellationToken.None);
        return await services.GetRequiredService<InvoiceSendService>().SendAsync(document, new SendDocument(recipients.Length == 0 ? null : recipients), () => InvoiceMail.ComposeAsync(document, services, CancellationToken.None), Guid.NewGuid(), CancellationToken.None);
    }

    private static async Task<List<InvoiceSend>> SendsAsync(ServiceProvider host, Guid? invoice = null, string? recipient = null, int limit = 50, SendPosition? after = null)
    {
        await using var scope = host.CreateAsyncScope();
        return [.. (await scope.ServiceProvider.GetRequiredService<InvoiceSendService>().ListAsync(invoice, recipient, limit, after, CancellationToken.None)).Items];
    }

    // The mail dispatcher sends what is due and publishes the outcome; the outbox delivers it to this module.
    private static async Task DeliverAsync(ServiceProvider host)
    {
        await host.GetRequiredService<MailDispatcher>().RunOnceAsync(CancellationToken.None);
        await host.GetRequiredService<OutboxDispatcher>().DispatchDueAsync(CancellationToken.None);
    }

    private static async Task<string> OutboxTextAsync(ServiceProvider host)
    {
        await using var scope = host.CreateAsyncScope();
        return string.Join('\n', await scope.ServiceProvider.GetRequiredService<EolentDbContext>().Outbox.AsNoTracking().Select(static r => r.Json).ToListAsync());
    }

    [Fact]
    [Trait("requirement", "PD3")]
    [Trait("requirement", "PD4")]
    public async Task A_sent_invoice_is_one_message_with_the_file_of_its_trace_and_the_outcome_comes_from_the_mail_module()
    {
        var catcher = new Catcher();
        await using var host = await MailHostAsync(catcher);
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, rate) = await SetUpAsync(host);
        var (id, number) = await ConfirmOneAsync(host, seller, rate, new DateOnly(2026, 11, 24));

        var send = await SendAsync(host, id, "Ann@Example.org", "bob@example.org");
        Assert.Equal(SendStatuses.Queued, Assert.Single(await SendsAsync(host, id)).Status);
        await DeliverAsync(host);
        await DeliverAsync(host);

        var mail = Assert.Single(catcher.Received);
        Assert.Equal(["Ann@Example.org", "bob@example.org"], mail.To);
        Assert.Equal("info@example.test", mail.ReplyTo);
        Assert.Equal($"Invoice {number} from Seller Ltd", mail.Subject);
        var file = Assert.Single(mail.Attachments!);
        Assert.Equal((number + ".pdf", "application/pdf"), (file.Name, file.ContentType));
        var trace = Assert.Single(await SendsAsync(host, id));
        Assert.Equal((send.Id, SendStatuses.Sent, (string?)null), (trace.Id, trace.Status, trace.FailureReason));
        Assert.Equal(SHA256.HashData(file.Content), trace.PdfSha256);
        Assert.Equal(["Ann@Example.org", "bob@example.org"], trace.RecipientList());
        Assert.DoesNotContain("example.org", (await OutboxTextAsync(host)).ToLowerInvariant(), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("requirement", "PD4")]
    public async Task The_longest_list_of_recipients_is_stored_whole_and_each_of_them_is_found()
    {
        // Ten addresses of 254 characters, the most the mail module takes: the column of the trace holds them all.
        static string Address(int i)
        {
            var domain = $".{new string('b', 60)}.{new string('c', 60)}.{new string('d', 50)}.test";
            var local = new string('a', 50) + $"{i}@";
            return local + new string('e', 254 - local.Length - domain.Length) + domain;
        }

        var catcher = new Catcher();
        await using var host = await MailHostAsync(catcher);
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, rate) = await SetUpAsync(host);
        var (id, _) = await ConfirmOneAsync(host, seller, rate, new DateOnly(2026, 11, 24));
        var longest = Enumerable.Range(0, InvoiceSendService.MaxRecipients).Select(static i => Address(i)).ToArray();

        await SendAsync(host, id, longest);

        Assert.Equal(longest, Assert.Single(await SendsAsync(host, id)).RecipientList());
        Assert.Single(await SendsAsync(host, recipient: longest[0]));
        Assert.Single(await SendsAsync(host, recipient: longest[^1]));
        Assert.Empty(await SendsAsync(host, recipient: longest[0][1..]));
    }

    [Fact]
    [Trait("requirement", "PD4")]
    public async Task A_reason_that_is_no_code_is_not_kept_because_it_can_quote_an_address()
    {
        var catcher = new Catcher { Answer = MailSendResult.Permanently("550 <ann@example.org> rejected") };
        await using var host = await MailHostAsync(catcher);
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, rate) = await SetUpAsync(host);
        var (id, _) = await ConfirmOneAsync(host, seller, rate, new DateOnly(2026, 11, 24));

        await SendAsync(host, id, "ann@example.org");
        await DeliverAsync(host);

        var trace = Assert.Single(await SendsAsync(host, id));
        Assert.Equal((SendStatuses.Failed, (string?)null), (trace.Status, trace.FailureReason));
    }

    [Fact]
    [Trait("requirement", "PD4")]
    public async Task A_message_the_relay_refuses_leaves_the_trace_failed_with_the_reason()
    {
        var catcher = new Catcher { Answer = MailSendResult.Permanently(MailFailure.Rejected) };
        await using var host = await MailHostAsync(catcher);
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, rate) = await SetUpAsync(host);
        var (id, _) = await ConfirmOneAsync(host, seller, rate, new DateOnly(2026, 11, 24));

        await SendAsync(host, id, "ann@example.org");
        await DeliverAsync(host);

        var trace = Assert.Single(await SendsAsync(host, id));
        Assert.Equal((SendStatuses.Failed, MailFailure.Rejected), (trace.Status, trace.FailureReason));
    }

    [Fact]
    [Trait("requirement", "PD3")]
    public async Task A_send_that_is_not_saved_sends_nothing_and_leaves_no_trace()
    {
        var catcher = new Catcher();
        var failing = new FailingSave();
        await using var host = await MailHostAsync(catcher, failing);
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, rate) = await SetUpAsync(host);
        var (id, _) = await ConfirmOneAsync(host, seller, rate, new DateOnly(2026, 11, 24));

        failing.On = true;
        await Assert.ThrowsAnyAsync<Exception>(() => SendAsync(host, id, "ann@example.org"));
        failing.On = false;
        await DeliverAsync(host);

        Assert.Empty(catcher.Received);
        Assert.Empty(await SendsAsync(host, id));
    }

    [Fact]
    [Trait("requirement", "PD4")]
    [Trait("requirement", "PD5")]
    public async Task Traces_are_found_by_a_whole_address_within_the_tenant_and_lose_it_when_asked_or_when_the_customer_is_erased()
    {
        var catcher = new Catcher();
        await using var host = await MailHostAsync(catcher);
        using var tenant = AmbientTenantContext.Use(TenantA);
        var (seller, rate) = await SetUpAsync(host);
        var (id, _) = await ConfirmOneAsync(host, seller, rate, new DateOnly(2026, 11, 24));
        var first = await SendAsync(host, id, "Joann@Example.org");
        var second = await SendAsync(host, id, "ann@example.org", "bob@example.org");

        Assert.Equal(second.Id, Assert.Single(await SendsAsync(host, recipient: "ANN@example.ORG")).Id);
        Assert.Equal(first.Id, Assert.Single(await SendsAsync(host, recipient: "joann@example.org")).Id);
        Assert.Empty(await SendsAsync(host, recipient: "nn@example.org"));
        using (AmbientTenantContext.Use(TenantB))
        {
            Assert.Empty(await SendsAsync(host, recipient: "ann@example.org"));
            Assert.Empty(await SendsAsync(host, id));
        }

        // Newest first, a page at a time.
        var page = Assert.Single(await SendsAsync(host, id, limit: 1));
        Assert.Equal(second.Id, page.Id);
        Assert.Equal(first.Id, Assert.Single(await SendsAsync(host, id, limit: 1, after: new SendPosition(page.CreatedAt, page.Id))).Id);

        await using (var scope = host.CreateAsyncScope())
        {
            var forgotten = await scope.ServiceProvider.GetRequiredService<InvoiceSendService>().ForgetRecipientsAsync(first.Id, CancellationToken.None);
            Assert.Null(forgotten.RecipientList());
        }

        Assert.Empty(await SendsAsync(host, recipient: "joann@example.org"));

        await using (var scope = host.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<IOutbox>().Publish("parties.company.erased", new { id = CustomerCompany }, CustomerCompany.ToString());
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(CancellationToken.None);
        }

        await host.GetRequiredService<OutboxDispatcher>().DispatchDueAsync(CancellationToken.None);

        var traces = await SendsAsync(host, id);
        Assert.Equal(2, traces.Count);
        Assert.All(traces, static t =>
        {
            Assert.Null(t.Recipients);
            Assert.Equal(32, t.PdfSha256.Length);
        });
    }
}
