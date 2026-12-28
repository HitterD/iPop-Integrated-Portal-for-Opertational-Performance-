using IPop.Application.Tickets;
using IPop.Infrastructure.Tickets;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPop.Tests;

/// The technician preview only knows the ticket id (a UUID). Run through the real HttpIdeskClient against
/// iDesk's own rules for which reference each read accepts.
public partial class TicketTests
{
    private static (TicketService Svc, IdeskContract.Reads Idesk) Preview(TestDb t)
    {
        var idesk = new IdeskContract.Reads();
        var client = new HttpIdeskClient(new HttpClient(idesk),
            new IdeskOptions { BaseUrl = "https://idesk.test/api/v1/integrations/ipop/", ClientId = "ipop", ClientSecret = Secret },
            NullLogger<HttpIdeskClient>.Instance);
        var svc = new TicketService(t.Db, client, new TicketModuleCache(), new RecordingGateway(), new RecordingRealtime(),
            NullLogger<TicketService>.Instance);
        return (svc, idesk);
    }

    [Fact]
    public async Task Technician_preview_by_uuid_is_not_found_on_an_idesk_that_reads_by_number_only()
    {
        using var t = new TestDb();
        var tech = t.AddUser(Agent);
        var id = Guid.NewGuid();
        var (svc, idesk) = Preview(t);
        idesk.ReadsById = false;
        idesk.Tickets.Add(new(id.ToString("D"), "051026-SEC-0003", Requester, tech.Nik));

        Assert.Equal(IdeskPreviewKind.NotFound, (await svc.GetIdeskPreviewAsync(tech.Id, id)).Kind);
        Assert.Equal(IdeskPreviewKind.NotFound, (await svc.GetIdeskDetailAsync(tech.Id, id)).Kind);
        Assert.Equal([id.ToString("D"), id.ToString("D")], idesk.Asked);
    }

    [Fact]
    public async Task Technician_preview_by_uuid_shows_the_ticket_and_reads_its_chat_by_number()
    {
        using var t = new TestDb();
        var tech = t.AddUser(Agent);
        var id = Guid.NewGuid();
        var (svc, idesk) = Preview(t);
        idesk.Tickets.Add(new(id.ToString("D"), "051026-SEC-0003", Requester, tech.Nik));

        var preview = await svc.GetIdeskPreviewAsync(tech.Id, id);

        Assert.Equal(IdeskPreviewKind.Ok, preview.Kind);
        Assert.Equal("051026-SEC-0003", preview.Preview!.TicketNumber);
        Assert.False(preview.Preview.MessagesUnavailable);
        Assert.Equal([id.ToString("D"), "051026-SEC-0003/messages"], idesk.Asked);
    }
}
