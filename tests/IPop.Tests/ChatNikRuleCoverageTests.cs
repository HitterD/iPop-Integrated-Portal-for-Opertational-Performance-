using System.Net;
using System.Text.Json;
using IPop.Api.Endpoints;
using IPop.Application.Chat;
using IPop.Application.Hris;
using IPop.Application.Search;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static IPop.Tests.ChatNikPrivacyWorld;

namespace IPop.Tests;

/// The privacy rules are held to the DTOs FIELD BY FIELD, not by type name: whatever NIK-looking property a Chat DTO has now or gets later
/// (any case, any collection of strings, behind object or a dictionary), it must come out of the redaction blank, or the response is refused.
public class ChatNikRuleCoverageTests
{
    private static IEnumerable<Type> ChatTypes() => typeof(MessageDto).Assembly.GetTypes()
        .Where(t => t.Namespace == "IPop.Application.Chat" && t.IsPublic && !t.IsAbstract && !t.IsGenericTypeDefinition && !t.IsEnum && !t.IsNested && t.GetConstructors().Length > 0);

    [Fact]
    public void Every_property_named_nik_in_any_Chat_type_is_blanked_by_the_rules_down_to_each_field()
    {
        var checkedTypes = 0;
        foreach (var t in ChatTypes().Where(t => ChatNikRedaction.CarriesNik(t)))
        {
            var filled = NikFiller.Build(t)!;
            Assert.True(NikFiller.NikValues(filled).Any(v => v.StartsWith(NikFiller.Marker)), $"{t.Name}: the filler found no NIK value (the walker and the detector disagree)");
            var redacted = ChatNikRedaction.Apply(filled, Guid.NewGuid(), "NOT-ANY-OF-THEM");
            Assert.True(redacted is not null, $"{t.Name} carries a NIK field but ChatNikRedaction has no rule for it (add one)");
            Assert.True(NikFiller.NikValues(redacted).All(v => !v.Contains(NikFiller.Marker)), $"{t.Name}: a NIK-named property survives redaction: {string.Join(",", NikFiller.NikValues(redacted))}");
            checkedTypes++;
        }
        Assert.True(checkedTypes >= 8, $"the scan found only {checkedTypes} Chat types with a NIK field");
    }

    [Fact]
    public void The_same_holds_for_the_list_wrappers_and_the_picker_types_the_endpoints_return()
    {
        object[] wrapped =
        [
            NikFiller.Build(typeof(PagedResult<MessageDto>))!, NikFiller.Build(typeof(PagedResult<RoomListDto>))!,
            NikFiller.Build(typeof(List<MessageDto>))!, NikFiller.Build(typeof(List<RoomListDto>))!, NikFiller.Build(typeof(List<RoomMediaItemDto>))!, NikFiller.Build(typeof(List<MemberDto>))!,
            NikFiller.Build(typeof(ChatUserEndpoints.SearchHit))!, NikFiller.Build(typeof(List<ChatUserEndpoints.SearchHit>))!, NikFiller.Build(typeof(ChatUserEndpoints.DirectoryRow))!,
            NikFiller.Build(typeof(List<ChatUserEndpoints.DirectoryRow>))!, NikFiller.Build(typeof(DirectoryEmployee))!, NikFiller.Build(typeof(PeoplePageDto))!,
        ];
        foreach (var filled in wrapped)
        {
            var redacted = ChatNikRedaction.Apply(filled, Guid.NewGuid(), null);
            Assert.True(redacted is not null, $"{filled.GetType().Name} has no rule");
            // "Manager NIK" and the like: nothing named *nik* is left holding the filler.
            Assert.DoesNotContain(NikFiller.NikValues(redacted), v => v.Contains(NikFiller.Marker));
        }
    }

    private sealed record LowerNik(string nik);
    private sealed record ListOfNiks(string Name, List<string> Niks);
    private sealed record ArrayOfNiks(string Name, string[] OtherNiks);
    private sealed record Holder(string Name, object Payload);
    private sealed record Nested(string Name, ListOfNiks Inner);
    private sealed record ByNik(string Name, Dictionary<string, int> Counts);
    private sealed record ByNikObject(string Name, IReadOnlyDictionary<string, object> Extra);
    private sealed record ByGuid(string Name, Dictionary<Guid, int> Counts);
    private sealed record Plain(string Name, int Count, List<string> Tags, Guid Id);
    private sealed record ObjectList(string Name, List<object> Items);
    private sealed record ObjectEnumerable(string Name, IEnumerable<object> Items);
    private sealed record ObjectArray(string Name, object[] Items);
    private sealed record JsonProp(string Name, System.Text.Json.JsonElement Body);
    private sealed record JsonNodeProp(string Name, System.Text.Json.Nodes.JsonNode? Body);
    private sealed record PairProp(string Name, KeyValuePair<string, string> Pair);
    private sealed record TupleProp(string Name, (string, string) Pair);
    /// A record DERIVED from a ruled DTO, with a NIK field of its own: the base rule blanks the base fields only.
    private sealed record ForwardedMessage(Guid Id, Guid RoomId, Guid SenderId, string SenderName, string SenderNik, string Type, string Content, DateTime CreatedAt, DateTime? EditedAt,
        bool IsDeleted, string? DeletedByType, Guid? ReplyToId, ReplyPreviewDto? ReplyPreview, Guid? ThreadParentId, int ThreadReplyCount, DateTime? LastThreadReplyAt,
        IReadOnlyList<AttachmentDto> Attachments, IReadOnlyList<ReactionGroupDto> Reactions, IReadOnlyList<string> MentionedNiks, bool MentionsAll, Guid IdempotencyKey, string ForwarderNik)
        : MessageDto(Id, RoomId, SenderId, SenderName, SenderNik, Type, Content, CreatedAt, EditedAt, IsDeleted, DeletedByType, ReplyToId, ReplyPreview, ThreadParentId, ThreadReplyCount, LastThreadReplyAt, Attachments, Reactions, MentionedNiks, MentionsAll, IdempotencyKey);

    [Fact]
    public void The_detector_sees_a_NIK_in_any_case_any_string_collection_inside_object_and_dictionaries_and_nested_DTOs()
    {
        foreach (var t in new[] { typeof(LowerNik), typeof(ListOfNiks), typeof(ArrayOfNiks), typeof(Holder), typeof(Nested), typeof(ByNik), typeof(ByNikObject), typeof(List<ListOfNiks>), typeof(PagedResult<LowerNik>) })
        {
            Assert.True(ChatNikRedaction.CarriesNik(t), $"{t.Name} must be treated as carrying a NIK");
            Assert.Null(ChatNikRedaction.Apply(NikFiller.Build(t)!, Guid.NewGuid(), null));        // no rule for it: refused, never passed through
        }
        // ...and it does not cry wolf for shapes that cannot hold one.
        foreach (var t in new[] { typeof(Plain), typeof(ByGuid), typeof(DeletedDto), typeof(ReactionDto), typeof(SeenByDto), typeof(MessageAckDto), typeof(ForwardOriginDto), typeof(PinnedMessageDto), typeof(MembershipAuditDto) })
            Assert.False(ChatNikRedaction.CarriesNik(t), $"{t.Name} carries no NIK");
        var anon = new { code = "x", message = "y" };
        Assert.False(ChatNikRedaction.CarriesNik(anon.GetType()));
        Assert.True(ChatNikRedaction.CarriesNik(new { nik = "A-1" }.GetType()));
    }

    // ── The filter: Results<A,B>, TypedResults, bare objects, anonymous objects, custom results ──

    private sealed class CustomResult : IResult { public Task ExecuteAsync(HttpContext httpContext) => Task.CompletedTask; }

    [Fact]
    public void Collections_of_object_json_values_key_value_pairs_and_derived_records_are_refused_not_passed()
    {
        var me = Guid.NewGuid();
        var member = new MemberDto(Guid.NewGuid(), "NIKLEAK-1", "n", "member", "on");
        // 1. object as an element / generic argument, at the top level and as a property
        Assert.Null(ChatNikRedaction.Apply(new List<object> { member }, me, null));
        Assert.Null(ChatNikRedaction.Apply(new object[] { member }, me, null));
        Assert.Null(ChatNikRedaction.Apply(new ObjectList("n", [member]), me, null));
        Assert.Null(ChatNikRedaction.Apply(new ObjectEnumerable("n", new object[] { member }), me, null));
        Assert.Null(ChatNikRedaction.Apply(new ObjectArray("n", [member]), me, null));
        // 2. System.Text.Json values: top level and as a property
        var json = System.Text.Json.JsonDocument.Parse("{\"nik\":\"NIKLEAK-2\"}").RootElement;
        Assert.Null(ChatNikRedaction.Apply(json, me, null));
        Assert.Null(ChatNikRedaction.Apply(System.Text.Json.Nodes.JsonNode.Parse("{\"nik\":\"NIKLEAK-3\"}")!, me, null));
        Assert.Null(ChatNikRedaction.Apply(System.Text.Json.Nodes.JsonNode.Parse("{\"niks\":[\"NIKLEAK-3\"]}")!.AsObject(), me, null));
        Assert.Null(ChatNikRedaction.Apply(new JsonProp("n", json), me, null));
        Assert.Null(ChatNikRedaction.Apply(new JsonNodeProp("n", null), me, null));
        // 4. key/value pairs and tuples with a string in them
        Assert.Null(ChatNikRedaction.Apply(new KeyValuePair<string, string>("NIKLEAK-4", "x"), me, null));
        Assert.Null(ChatNikRedaction.Apply(new PairProp("n", new("NIKLEAK-5", "x")), me, null));
        Assert.Null(ChatNikRedaction.Apply(new TupleProp("n", ("NIKLEAK-6", "x")), me, null));
        Assert.Null(ChatNikRedaction.Apply(new Dictionary<string, int> { ["NIKLEAK-7"] = 1 }, me, null));
        // 3. a record derived from a ruled DTO: refused at any depth, never blanked on its base fields only
        var derived = new ForwardedMessage(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "n", "NIKLEAK-8", "text", "hi", DateTime.UtcNow, null, false, null, null, null, null, 0, null, [], [], [], false, Guid.NewGuid(), "NIKLEAK-9");
        Assert.Null(ChatNikRedaction.Apply(derived, me, null));
        Assert.Null(ChatNikRedaction.Apply(new MessageResultDto(true, derived, null), me, null));
        Assert.Null(ChatNikRedaction.Apply(new PagedResult<MessageDto>([derived], 1, 1, 20), me, null));
        Assert.Null(ChatNikRedaction.Apply(new List<MessageDto> { derived }, me, null));
        Assert.Null(ChatNikRedaction.Apply(new PinnedChangeDto(Guid.NewGuid(), Guid.NewGuid(), true, "x", derived), me, null));
        // ...while the exact DTOs, and shapes that cannot hold a NIK, still pass or are blanked as before.
        Assert.NotNull(ChatNikRedaction.Apply(new List<MemberDto> { member }, me, null));
        Assert.Same(((object)new Plain("n", 1, ["a"], Guid.NewGuid())).GetType(), ChatNikRedaction.Apply(new Plain("n", 1, ["a"], Guid.NewGuid()), me, null)!.GetType());
        Assert.NotNull(ChatNikRedaction.Apply(new Dictionary<Guid, int> { [Guid.NewGuid()] = 1 }, me, null));
    }

    [Fact]
    public async Task The_filter_refuses_what_it_cannot_clear_whatever_the_wrapper_and_clears_what_it_has_a_rule_for()
    {
        using var w = new ChatNikPrivacyWorld();
        var msg = new MessageDto(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "X", "NIKLEAK-A", "text", "hi", DateTime.UtcNow, null, false, null, null, null, null, 0, null, [], [], ["NIKLEAK-B"], false, Guid.NewGuid());
        var (app, c) = await w.StartAsync(a =>
        {
            RouteHandlerBuilder F(RouteHandlerBuilder b) => b.RequireAuthorization().AddEndpointFilter<ChatNikFilter>();
            F(a.MapGet("/api/chat/__t/union-unruled", Results<Ok<LowerNik>, NotFound> () => TypedResults.Ok(new LowerNik("NIKLEAK-1"))));
            F(a.MapGet("/api/chat/__t/union-ruled", Results<Ok<MessageDto>, NotFound> () => TypedResults.Ok(msg)));
            F(a.MapGet("/api/chat/__t/union-notfound", Results<Ok<MessageDto>, NotFound> () => TypedResults.NotFound()));
            F(a.MapGet("/api/chat/__t/typed-ruled", () => TypedResults.Ok(msg)));
            F(a.MapGet("/api/chat/__t/anon-lower", () => Results.Ok(new { nik = "NIKLEAK-2", name = "x" })));
            F(a.MapGet("/api/chat/__t/anon-clean", () => Results.Ok(new { code = "x", message = "y" })));
            F(a.MapGet("/api/chat/__t/list", () => Results.Ok(new ListOfNiks("n", ["NIKLEAK-3"]))));
            F(a.MapGet("/api/chat/__t/array", () => Results.Ok(new ArrayOfNiks("n", ["NIKLEAK-4"]))));
            F(a.MapGet("/api/chat/__t/object", () => Results.Ok(new Holder("n", new LowerNik("NIKLEAK-5")))));
            F(a.MapGet("/api/chat/__t/dict", () => Results.Ok(new ByNik("n", new() { ["NIKLEAK-6"] = 1 }))));
            F(a.MapGet("/api/chat/__t/custom", () => new CustomResult()));
            F(a.MapGet("/api/chat/__t/status-with-value", () => Results.Json(msg, statusCode: 409)));
        });
        try
        {
            async Task<(HttpStatusCode, string)> Get(string path, bool admin = false)
            {
                var res = await c.SendAsync(Req(HttpMethod.Get, "/api/chat/__t/" + path, admin ? AdmNik : MeNik, admin));
                return (res.StatusCode, await res.Content.ReadAsStringAsync());
            }
            foreach (var refused in new[] { "union-unruled", "anon-lower", "list", "array", "object", "dict", "custom" })
            {
                var (code, body) = await Get(refused);
                Assert.True(code == HttpStatusCode.InternalServerError, $"{refused} must be refused, got {(int)code}: {body}");
                Assert.DoesNotContain("NIKLEAK", body);
                Assert.Contains("nik_redaction_missing", body);
            }
            foreach (var ruled in new[] { "union-ruled", "typed-ruled" })
            {
                var (code, body) = await Get(ruled);
                Assert.Equal(HttpStatusCode.OK, code);
                Assert.DoesNotContain("NIKLEAK", body);
                Assert.Contains("\"senderNik\":\"\"", body);
            }
            var (nf, _) = await Get("union-notfound"); Assert.Equal(HttpStatusCode.NotFound, nf);
            var (ok, clean) = await Get("anon-clean"); Assert.Equal(HttpStatusCode.OK, ok); Assert.Contains("\"code\":\"x\"", clean);
            var (st, sbody) = await Get("status-with-value"); Assert.Equal(HttpStatusCode.Conflict, st); Assert.DoesNotContain("NIKLEAK", sbody);   // the status survives the rewrite
            // An admin is never filtered, whatever the shape.
            Assert.Contains("NIKLEAK-2", (await Get("anon-lower", admin: true)).Item2);
            Assert.Contains("NIKLEAK-A", (await Get("union-ruled", admin: true)).Item2);
        }
        finally { c.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }

    [Fact]
    public async Task Every_GET_route_of_every_Chat_group_still_answers_an_ordinary_user_nothing_is_refused_as_unruled()
    {
        using var w = new ChatNikPrivacyWorld();
        var (app, c) = await w.StartAsync(a => ChatGroupSettingsEndpointsMap(a));
        try
        {
            var routes = ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()
                .Where(e => e.RoutePattern.RawText!.StartsWith("/api/chat") && e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains("GET") == true)
                .Select(e => e.RoutePattern.RawText!).Distinct().ToList();
            Assert.True(routes.Count >= 25, $"expected the whole Chat surface, found {routes.Count} GET routes");
            foreach (var raw in routes)
            {
                var path = System.Text.RegularExpressions.Regex.Replace(raw, @"\{(\w+)(:guid)?\??\}", m => m.Groups[1].Value switch
                {
                    "roomId" => w.Group.Id.ToString(), "id" or "parentId" or "messageId" => w.Hello.Id.ToString(), "key" => w.Ra.Id.ToString(), "name" => "x.png", _ => Guid.NewGuid().ToString(),
                });
                var res = await c.SendAsync(Req(HttpMethod.Get, path, MeNik));
                var body = await res.Content.ReadAsStringAsync();
                Assert.DoesNotContain("nik_redaction_missing", body);
                Assert.True(!Others.Any(n => body.Contains(n)), $"{raw} leaked a NIK: {body[..Math.Min(300, body.Length)]}");
            }
        }
        finally { c.Dispose(); await app.StopAsync(); await app.DisposeAsync(); }
    }

    private static void ChatGroupSettingsEndpointsMap(WebApplication a) => a.MapChatGroupSettings();
}
