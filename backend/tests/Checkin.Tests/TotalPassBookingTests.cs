using System.Net;
using System.Text;
using Checkin.Application.DTOs.Bookings;
using Checkin.Application.Exceptions;
using Checkin.Application.Ports.Integrations;
using Checkin.Application.UseCases.Bookings;
using Checkin.Application.UseCases.CheckinPoints;
using Checkin.Application.UseCases.Students;
using Checkin.Domain.Entities;
using Checkin.Domain.Enums;
using Checkin.Infrastructure.TotalPass;
using Checkin.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Checkin.Tests;

/// <summary>
/// Agenda e reservas do TotalPass: contrato HTTP da API "Booking - New" (adapter) e as regras do
/// BookingService — aula publicada nos dois apps com vagas separadas, ocorrência avulsa por horário
/// em horário de São Paulo, e o registro das reservas que chegam pelo webhook.
/// </summary>
public class TotalPassBookingTests
{
    private const string TenantId = "tenant-1";
    private const string PlaceKey = "place-key";
    private const string WebhookKey = "chave-url";

    // ---- Adapter -------------------------------------------------------------------------

    private sealed class ScriptedHandler : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Url, string? Body, string? Auth)> Calls { get; } = new();
        public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.OK);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            Calls.Add((request.Method, request.RequestUri!.ToString(), body, request.Headers.Authorization?.ToString()));
            return Respond(request);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static TotalPassBookingGatewayAdapter Adapter(ScriptedHandler handler) =>
        new(new HttpClient(handler),
            Options.Create(new TotalPassOptions { PartnerApiKey = "partner", WebhookBaseUrl = "https://omniclub.run" }),
            new TotalPassTokenCache(), NullLogger<TotalPassBookingGatewayAdapter>.Instance);

    private static HttpResponseMessage AuthOr(HttpRequestMessage r, Func<HttpResponseMessage> other) =>
        r.RequestUri!.AbsolutePath == "/partner/auth"
            ? Json(HttpStatusCode.Created, """{"partner":{"name":"OmniClub"},"place":{"name":"DVP-HML-266"},"token":"jwt-booking"}""")
            : other();

    [Fact]
    public async Task CreateOccurrence_sends_documented_local_date_and_12h_time()
    {
        var handler = new ScriptedHandler
        {
            Respond = r => AuthOr(r, () => Json(HttpStatusCode.Created, """{"eventId":555,"eventOccurrenceUuid":"occ-uuid-1","slots":8}""")),
        };

        var result = await Adapter(handler).CreateOccurrenceAsync(PlaceKey, new TotalPassOccurrenceRequest(
            "Tênis Iniciante", "Prof. Ana", "Fundamentos", 60, 8, 78422, new DateTime(2026, 11, 16, 18, 0, 0), "slot-abc"));

        Assert.Equal(new TotalPassOccurrence("555", "occ-uuid-1"), result);
        var call = handler.Calls.Last();
        Assert.Equal("https://booking-api.totalpass.com/partner/event-occurrence", call.Url);
        Assert.Equal("Bearer jwt-booking", call.Auth);
        Assert.Contains("\"eventDate\":\"2026-11-16\"", call.Body);
        Assert.Contains("\"startTime\":\"06:00 PM\"", call.Body);
        Assert.Contains("\"timezone\":\"pt-BR\"", call.Body);
        Assert.Contains("\"planId\":78422", call.Body);
        Assert.Contains("\"slots\":8", call.Body);
        Assert.Contains("\"duration\":60", call.Body);
        Assert.Contains("\"responsible\":\"Prof. Ana\"", call.Body);
        Assert.Contains("\"externalReference\":\"slot-abc\"", call.Body);
    }

    [Fact]
    public async Task CreateOccurrence_refused_returns_null_instead_of_throwing()
    {
        var handler = new ScriptedHandler
        {
            Respond = r => AuthOr(r, () => Json(HttpStatusCode.BadRequest, """{"message":["startDate must be a valid ISO 8601 date string"]}""")),
        };

        Assert.Null(await Adapter(handler).CreateOccurrenceAsync(PlaceKey,
            new TotalPassOccurrenceRequest("x", "y", null, 60, 1, 1, DateTime.Now, "s")));
    }

    [Fact]
    public async Task Expired_token_is_renewed_once_and_the_call_retried()
    {
        var calls = 0;
        var handler = new ScriptedHandler
        {
            Respond = r => AuthOr(r, () => ++calls == 1
                ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
                : Json(HttpStatusCode.OK, """{"name":"DVP-HML-266","Plans":[{"id":78422,"name":"Plano Portal Developers","code":"R5FK8NDY","deletedAt":null}]}""")),
        };

        var plans = await Adapter(handler).ListPlansAsync(PlaceKey);

        Assert.Equal(new TotalPassPlan(78422, "Plano Portal Developers", "R5FK8NDY"), Assert.Single(plans));
        Assert.Equal(2, handler.Calls.Count(c => c.Url.EndsWith("/partner/auth")));
    }

    [Fact]
    public async Task Subscribe_registers_public_booking_url()
    {
        var handler = new ScriptedHandler { Respond = r => AuthOr(r, () => Json(HttpStatusCode.Created, """{"status":"success","code":200}""")) };

        await Adapter(handler).SubscribeBookingWebhookAsync(PlaceKey, "/api/integrations/totalpass/bookings/abc");

        var call = handler.Calls.Single(c => c.Url.EndsWith("/partner/webhook/subscribe"));
        Assert.Equal("https://booking-api.totalpass.com/partner/webhook/subscribe", call.Url);
        Assert.Equal("""{"webhook_url":"https://omniclub.run/api/integrations/totalpass/bookings/abc"}""", call.Body);

        // O OmniClub não confirma reserva a reserva: fixa hasSlotConfirmation=false na unidade.
        var config = handler.Calls.Last();
        Assert.Equal(HttpMethod.Put, config.Method);
        Assert.Equal("https://booking-api.totalpass.com/partner/places/update-configs", config.Url);
        Assert.Equal("""{"hasSlotConfirmation":false}""", config.Body);
    }

    // Exemplo de GET /partner/slot da documentação (encurtado).
    private const string SlotsResponse = """
        [{"_id":"657a1c812244207e106c7b2c","userId":907412,"status":"active",
          "user":{"id":"663b","name":"Jose da Silva","email":"email@email.com","phone":"(00) 00000-0000","document_number":"62422254098","document_type":"cpf","code":"AA1122AA"},
          "eventId":5,"startTimeId":"e60b9193-44fd-4c9a-9eb7-9e79ad494a0f","startTime":"18:00","endTime":"18:45","slotDate":"2023-12-14T21:00:00.000Z","seat":null}]
        """;

    [Fact]
    public async Task ListReservations_queries_the_date_window_and_reads_occurrence_and_user()
    {
        var handler = new ScriptedHandler { Respond = r => AuthOr(r, () => Json(HttpStatusCode.OK, SlotsResponse)) };

        var list = await Adapter(handler).ListReservationsAsync(PlaceKey, new DateOnly(2023, 12, 7), new DateOnly(2024, 1, 4));

        Assert.Equal("https://booking-api.totalpass.com/partner/slot?slotDateFrom=2023-12-07&slotDateTo=2024-01-04", handler.Calls.Last().Url);
        var r = Assert.Single(list);
        Assert.Equal("657a1c812244207e106c7b2c", r.SlotId);
        Assert.Equal("active", r.Status);
        Assert.Equal("5", r.EventId);
        Assert.Equal("e60b9193-44fd-4c9a-9eb7-9e79ad494a0f", r.OccurrenceUuid);
        Assert.Equal(new DateTime(2023, 12, 14, 21, 0, 0, DateTimeKind.Utc), r.SlotDate);
        Assert.Equal("AA1122AA", r.User.Code);
        Assert.Equal("62422254098", r.User.DocumentNumber);
    }

    [Fact]
    public async Task UpdateOccurrenceSlots_puts_new_total_and_surfaces_totalpass_refusal()
    {
        var handler = new ScriptedHandler
        {
            Respond = r => AuthOr(r, () => Json(HttpStatusCode.UnprocessableEntity,
                """{"message":"The number of total slots cannot be reduced below the number of reserved slots"}""")),
        };

        var ex = await Assert.ThrowsAsync<TotalPassException>(() => Adapter(handler).UpdateOccurrenceSlotsAsync(PlaceKey, "occ-1", 2));

        Assert.Contains("cannot be reduced below", ex.Message);
        var call = handler.Calls.Last();
        Assert.Equal(HttpMethod.Put, call.Method);
        Assert.Equal("https://booking-api.totalpass.com/partner/event-occurrence/occ-1/slot", call.Url);
        Assert.Equal("""{"slots":2}""", call.Body);
    }

    [Fact]
    public async Task Delete_calls_are_idempotent_when_totalpass_has_nothing_left()
    {
        var handler = new ScriptedHandler
        {
            Respond = r => AuthOr(r, () => r.RequestUri!.AbsolutePath.StartsWith("/partner/slot/")
                ? Json(HttpStatusCode.BadRequest, """{"title":"already_canceled","message":"Already canceled"}""")
                : Json(HttpStatusCode.NotFound, """{"message":"Event not found"}""")),
        };
        var adapter = Adapter(handler);

        await adapter.DeleteOccurrenceAsync(PlaceKey, "occ-1");
        await adapter.CancelReservationAsync(PlaceKey, "657a1c812244207e106c7b2c");
        await adapter.UnsubscribeBookingWebhookAsync(PlaceKey);

        Assert.Contains(handler.Calls, c => c.Method == HttpMethod.Delete && c.Url.EndsWith("/partner/event-occurrence/occ-1"));
        Assert.Contains(handler.Calls, c => c.Method == HttpMethod.Delete && c.Url.EndsWith("/partner/slot/657a1c812244207e106c7b2c"));
        Assert.Contains(handler.Calls, c => c.Method == HttpMethod.Delete && c.Url == "https://booking-api.totalpass.com/partner/webhook");
    }

    // ---- BookingService --------------------------------------------------------------------

    private readonly FakeCheckinPointRepository _points = new();
    private readonly FakeClassRepository _classes = new();
    private readonly FakeClassSlotRepository _slots = new();
    private readonly FakeBookingRepository _bookings = new();
    private readonly FakeStudentRepository _students = new();
    private readonly Mock<IWellhubBookingGateway> _wellhub = new();
    private readonly Mock<ITotalPassBookingGateway> _totalPass = new();
    private readonly CheckinPoint _point;

    public TotalPassBookingTests()
    {
        _point = new CheckinPoint
        {
            TenantId = TenantId, Name = "Dynamis Vila da Serra", ExternalId = "547050",
            TotalPassPlaceApiKey = PlaceKey, TotalPassWebhookKey = WebhookKey
        };
        _points.Points.Add(_point);
        _wellhub.SetupGet(g => g.IsConfigured).Returns(true);
        _wellhub.Setup(g => g.CreateClassAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<long>(), It.IsAny<CancellationToken>())).ReturnsAsync("wh-class-1");
        _wellhub.Setup(g => g.CreateSlotAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync("wh-slot-1");
        _totalPass.SetupGet(g => g.IsConfigured).Returns(true);
    }

    private BookingService Service() => new(_classes, _slots, _bookings, _students, _points, _wellhub.Object,
        new FakeCurrentTenantContext { TenantId = TenantId }, _totalPass.Object);

    private async Task<ClassDto> CreateBothAppsClass(BookingService service) =>
        await service.CreateClassAsync(new CreateClassRequest(_point.Id, "Tênis Iniciante", "Fundamentos", ProductId: 1217,
            PublishWellhub: true, PublishTotalPass: true, TotalPassPlanId: 78422, Instructor: "Prof. Ana"));

    [Fact]
    public async Task Class_for_totalpass_requires_a_plan()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Service().CreateClassAsync(
            new CreateClassRequest(_point.Id, "Aula", null, null, PublishWellhub: false, PublishTotalPass: true)));
    }

    [Fact]
    public async Task Slot_is_published_to_both_apps_with_separate_capacities_in_sao_paulo_time()
    {
        TotalPassOccurrenceRequest? sent = null;
        _totalPass.Setup(g => g.CreateOccurrenceAsync(PlaceKey, It.IsAny<TotalPassOccurrenceRequest>(), It.IsAny<CancellationToken>()))
            .Callback<string, TotalPassOccurrenceRequest, CancellationToken>((_, r, _) => sent = r)
            .ReturnsAsync(new TotalPassOccurrence("555", "occ-1"));
        var service = Service();
        var c = await CreateBothAppsClass(service);

        // 21:00 UTC = 18:00 em São Paulo
        var start = new DateTime(2026, 11, 16, 21, 0, 0, DateTimeKind.Utc);
        var slot = await service.CreateSlotAsync(new CreateSlotRequest(c.Id, start, start.AddHours(1), Capacity: 8, TotalPassCapacity: 4));

        Assert.Equal("wh-slot-1", slot.ExternalId);
        Assert.Equal(8, slot.Capacity);
        Assert.Equal("occ-1", slot.TotalPassOccurrenceUuid);
        Assert.Equal(4, slot.TotalPassCapacity);
        Assert.Equal(new DateTime(2026, 11, 16, 18, 0, 0), sent!.StartsAtLocal);
        Assert.Equal(4, sent.Slots);
        Assert.Equal(60, sent.DurationMinutes);
        Assert.Equal("Prof. Ana", sent.Responsible);
        Assert.Equal(slot.Id, sent.ExternalReference);
        Assert.Equal("555", _slots.Slots.Single().TotalPassEventId);
    }

    [Fact]
    public async Task Totalpass_only_class_does_not_touch_wellhub()
    {
        _totalPass.Setup(g => g.CreateOccurrenceAsync(It.IsAny<string>(), It.IsAny<TotalPassOccurrenceRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TotalPassOccurrence("556", "occ-2"));
        var service = Service();
        var c = await service.CreateClassAsync(new CreateClassRequest(_point.Id, "Beach", null, null, PublishWellhub: false, PublishTotalPass: true, TotalPassPlanId: 78422));
        var start = DateTime.UtcNow.AddDays(2);

        var slot = await service.CreateSlotAsync(new CreateSlotRequest(c.Id, start, start.AddHours(1), Capacity: 0, TotalPassCapacity: 6));

        Assert.Equal(0, slot.Capacity);
        Assert.Equal("occ-2", slot.TotalPassOccurrenceUuid);
        _wellhub.Verify(g => g.CreateClassAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);
        _wellhub.Verify(g => g.CreateSlotAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Sync_publishes_pending_future_slots_to_totalpass()
    {
        _totalPass.SetupSequence(g => g.CreateOccurrenceAsync(It.IsAny<string>(), It.IsAny<TotalPassOccurrenceRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((TotalPassOccurrence?)null)              // falhou na criação do horário
            .ReturnsAsync(new TotalPassOccurrence("557", "occ-3")); // sobe no Sincronizar
        var service = Service();
        var c = await CreateBothAppsClass(service);
        var start = DateTime.UtcNow.AddDays(3);
        var slot = await service.CreateSlotAsync(new CreateSlotRequest(c.Id, start, start.AddHours(1), 8, 4));
        Assert.Null(slot.TotalPassOccurrenceUuid);

        await service.SyncClassAsync(c.Id);

        Assert.Equal("occ-3", _slots.Slots.Single().TotalPassOccurrenceUuid);
    }

    // ---- Reservas que chegam pelo webhook --------------------------------------------------

    private ClassSlot SeedPublishedSlot()
    {
        _classes.Classes.Add(new WellhubClass { Id = "c1", TenantId = TenantId, CheckinPointId = _point.Id, Name = "Tênis", PublishTotalPass = true, TotalPassPlanId = 78422 });
        var slot = new ClassSlot
        {
            TenantId = TenantId, ClassId = "c1", StartsAt = DateTime.UtcNow.AddDays(1), EndsAt = DateTime.UtcNow.AddDays(1).AddHours(1),
            TotalPassCapacity = 4, TotalPassEventId = "555", TotalPassOccurrenceUuid = OccurrenceUuid
        };
        _slots.Slots.Add(slot);
        return slot;
    }

    private const string OccurrenceUuid = "231fd985-d3a3-40b3-99a8-c363fc26aaaa";

    /// <summary>Webhook como na doc "Subscribe": <c>event.id</c> é o eventOccurrenceUuid.</summary>
    private static TotalPassBookingData Booking(string status = "active") =>
        new(OccurrenceUuid, "slot-tp-1", status, new TotalPassUserInfo("EQ2B3FBK", "Cleveland Wolf", "c@mail.com", "6399907-8947", "66844563680", "cpf"));

    [Fact]
    public async Task New_totalpass_booking_is_recorded_as_confirmed_and_counts_a_spot()
    {
        var slot = SeedPublishedSlot();

        var dto = await Service().HandleTotalPassBookingAsync(WebhookKey, Booking(), "{}");

        Assert.Equal(BookingStatus.Confirmed, dto!.Status);
        Assert.Equal(1, slot.TotalPassBookedCount);
        var booking = Assert.Single(_bookings.Bookings);
        Assert.Equal(IntegrationApp.TotalPass, booking.App);
        Assert.Equal("Cleveland Wolf", Assert.Single(_students.Students).Name);
    }

    [Fact]
    public async Task Repeated_booking_event_is_idempotent_and_cancel_frees_the_spot()
    {
        var slot = SeedPublishedSlot();
        var service = Service();

        await service.HandleTotalPassBookingAsync(WebhookKey, Booking(), "{}");
        await service.HandleTotalPassBookingAsync(WebhookKey, Booking(), "{}");
        Assert.Single(_bookings.Bookings);
        Assert.Equal(1, slot.TotalPassBookedCount);

        await service.HandleTotalPassBookingAsync(WebhookKey, Booking("canceled"), "{}");
        Assert.Equal(BookingStatus.Canceled, _bookings.Bookings.Single().Status);
        Assert.Equal(0, slot.TotalPassBookedCount);
    }

    [Fact]
    public async Task ConfirmReservation_puts_confirmed_state_on_the_webhook_url()
    {
        var handler = new ScriptedHandler { Respond = r => AuthOr(r, () => Json(HttpStatusCode.OK, """{"_id":"s1","status":"confirmed"}""")) };
        const string url = "https://booking-api.totalpass.com/partner/slot/confirmSlot/64c1ad93a879333d436da6e8";

        Assert.True(await Adapter(handler).ConfirmReservationAsync(PlaceKey, url, confirmed: true));

        var call = handler.Calls.Last();
        Assert.Equal(HttpMethod.Put, call.Method);
        Assert.Equal(url, call.Url);
        Assert.Equal("""{"state":"confirmed"}""", call.Body);
        Assert.Equal("Bearer jwt-booking", call.Auth);
    }

    [Fact]
    public async Task ConfirmReservation_on_sandbox_authenticates_on_the_sandbox_server()
    {
        var handler = new ScriptedHandler { Respond = r => r.RequestUri!.AbsolutePath.EndsWith("/partner/auth")
            ? Json(HttpStatusCode.Created, r.RequestUri.Host.StartsWith("developers-api") ? """{"token":"jwt-sandbox"}""" : """{"token":"jwt-booking"}""")
            : Json(HttpStatusCode.OK, """{"status":"confirmed"}""") };
        const string url = "https://developers-api.totalpass.com/sandbox/partner/slot/confirmSlot/3643ef0e1d70b38e529d9215";

        Assert.True(await Adapter(handler).ConfirmReservationAsync(PlaceKey, url, confirmed: true));

        Assert.Equal("https://developers-api.totalpass.com/sandbox/partner/auth", handler.Calls[0].Url);
        Assert.Equal("Bearer jwt-sandbox", handler.Calls.Last().Auth);
    }

    [Fact]
    public async Task ConfirmReservation_refused_by_place_without_slot_confirmation_returns_false()
    {
        var handler = new ScriptedHandler { Respond = r => AuthOr(r, () => Json(HttpStatusCode.BadRequest, """{"message":"Place doesn't allow slot confirmation"}""")) };

        Assert.False(await Adapter(handler).ConfirmReservationAsync(PlaceKey, "https://booking-api.totalpass.com/partner/slot/confirmSlot/x", confirmed: true));
    }

    [Theory]
    [InlineData("https://evil.example.com/partner/slot/confirmSlot/x")]
    [InlineData("http://booking-api.totalpass.com/partner/slot/confirmSlot/x")]
    [InlineData("https://booking-api.totalpass.com/partner/plans")]
    public async Task ConfirmReservation_never_calls_urls_outside_totalpass(string url)
    {
        var handler = new ScriptedHandler();

        Assert.False(await Adapter(handler).ConfirmReservationAsync(PlaceKey, url, confirmed: true));
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task Booking_webhook_answers_the_confirmation_url_even_for_unknown_class()
    {
        const string url = "https://developers-api.totalpass.com/sandbox/partner/slot/confirmSlot/22a43c48";

        Assert.Null(await Service().HandleTotalPassBookingAsync(WebhookKey, Booking() with { EventId = "999", ConfirmationUrl = url }, "{}"));

        _totalPass.Verify(g => g.ConfirmReservationAsync(PlaceKey, url, true, null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Canceled_booking_is_not_confirmed()
    {
        SeedPublishedSlot();

        await Service().HandleTotalPassBookingAsync(WebhookKey, Booking("canceled") with { ConfirmationUrl = "https://booking-api.totalpass.com/partner/slot/confirmSlot/x" }, "{}");

        _totalPass.Verify(g => g.ConfirmReservationAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Booking_for_event_not_created_by_omniclub_is_ignored()
    {
        Assert.Null(await Service().HandleTotalPassBookingAsync(WebhookKey, Booking() with { EventId = "999" }, "{}"));
        Assert.Empty(_bookings.Bookings);
    }

    [Fact]
    public async Task Booking_whose_event_id_does_not_match_is_resolved_through_the_slot_api()
    {
        var slot = SeedPublishedSlot();
        _totalPass.Setup(g => g.GetReservationAsync(PlaceKey, "slot-tp-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TotalPassReservation("slot-tp-1", "active", "555", OccurrenceUuid, null, Booking().User));

        var dto = await Service().HandleTotalPassBookingAsync(WebhookKey, Booking() with { EventId = "outro-id" }, "{}");

        Assert.Equal(BookingStatus.Confirmed, dto!.Status);
        Assert.Equal(1, slot.TotalPassBookedCount);
    }

    // ---- Conciliação, cancelamento e vagas ---------------------------------------------------

    private static TotalPassReservation Reservation(string id, string status, string? occurrence = OccurrenceUuid) =>
        new(id, status, "555", occurrence, null, new TotalPassUserInfo("C" + id, "Aluno " + id, null, null, null, null));

    [Fact]
    public async Task Sync_records_missing_bookings_cancels_canceled_ones_and_ignores_foreign_classes()
    {
        var slot = SeedPublishedSlot();
        var service = Service();
        await service.HandleTotalPassBookingAsync(WebhookKey, Booking(), "{}"); // slot-tp-1 já veio pelo webhook
        DateOnly? from = null, to = null;
        _totalPass.Setup(g => g.ListReservationsAsync(PlaceKey, It.IsAny<DateOnly>(), It.IsAny<DateOnly>(), It.IsAny<CancellationToken>()))
            .Callback<string, DateOnly, DateOnly, CancellationToken>((_, f, t, _) => { from = f; to = t; })
            .ReturnsAsync(new[]
            {
                Reservation("slot-tp-1", "canceled"),       // cancelada lá depois do webhook
                Reservation("slot-tp-2", "active"),         // webhook perdido
                Reservation("slot-tp-3", "active", "x-y"),  // aula de fora do OmniClub
            });

        var result = await service.SyncTotalPassBookingsAsync();

        Assert.Equal((3, 1, 1, 1), (result.Found, result.Created, result.Canceled, result.Ignored));
        Assert.Empty(result.Errors);
        Assert.True(to!.Value.DayNumber - from!.Value.DayNumber <= 30); // limite do GET /partner/slot
        Assert.Equal(BookingStatus.Canceled, _bookings.Bookings.Single(b => b.ExternalBookingId == "totalpass:slot-tp-1").Status);
        Assert.Equal(BookingStatus.Confirmed, _bookings.Bookings.Single(b => b.ExternalBookingId == "totalpass:slot-tp-2").Status);
        Assert.Equal(1, slot.TotalPassBookedCount);
    }

    [Fact]
    public async Task Sync_reports_a_point_that_totalpass_refused_without_failing_the_rest()
    {
        _totalPass.Setup(g => g.ListReservationsAsync(PlaceKey, It.IsAny<DateOnly>(), It.IsAny<DateOnly>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TotalPassException("O TotalPass recusou a consulta de reservas (HTTP 401)."));

        var result = await Service().SyncTotalPassBookingsAsync();

        Assert.Contains("Dynamis Vila da Serra", Assert.Single(result.Errors));
    }

    [Fact]
    public async Task Cancel_totalpass_booking_cancels_there_and_frees_the_spot_here()
    {
        var slot = SeedPublishedSlot();
        var service = Service();
        var dto = await service.HandleTotalPassBookingAsync(WebhookKey, Booking(), "{}");

        var canceled = await service.CancelTotalPassBookingAsync(dto!.Id);

        _totalPass.Verify(g => g.CancelReservationAsync(PlaceKey, "slot-tp-1", It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(BookingStatus.Canceled, canceled.Status);
        Assert.Equal(0, slot.TotalPassBookedCount);

        await service.CancelTotalPassBookingAsync(dto.Id); // de novo: nada a fazer
        _totalPass.Verify(g => g.CancelReservationAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Capacity_cannot_go_below_active_bookings_and_is_sent_to_totalpass()
    {
        var slot = SeedPublishedSlot();
        slot.TotalPassBookedCount = 3;
        var service = Service();

        await Assert.ThrowsAsync<ArgumentException>(() => service.UpdateTotalPassCapacityAsync("c1", slot.Id, 2));

        var dto = await service.UpdateTotalPassCapacityAsync("c1", slot.Id, 10);
        Assert.Equal(10, dto.TotalPassCapacity);
        _totalPass.Verify(g => g.UpdateOccurrenceSlotsAsync(PlaceKey, OccurrenceUuid, 10, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Removing_slot_from_totalpass_deletes_occurrence_and_cancels_its_bookings()
    {
        var slot = SeedPublishedSlot();
        var service = Service();
        await service.HandleTotalPassBookingAsync(WebhookKey, Booking(), "{}");

        var dto = await service.RemoveSlotFromTotalPassAsync("c1", slot.Id);

        _totalPass.Verify(g => g.DeleteOccurrenceAsync(PlaceKey, OccurrenceUuid, It.IsAny<CancellationToken>()), Times.Once);
        Assert.Null(dto.TotalPassOccurrenceUuid);
        Assert.Equal(0, dto.TotalPassCapacity);
        Assert.Equal(BookingStatus.Canceled, _bookings.Bookings.Single().Status);

        // Sem vagas TotalPass, o "Sincronizar" não publica de novo.
        await service.SyncClassAsync("c1");
        _totalPass.Verify(g => g.CreateOccurrenceAsync(It.IsAny<string>(), It.IsAny<TotalPassOccurrenceRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Disconnect_removes_both_webhooks_and_rotates_the_url_key()
    {
        var checkin = new Mock<ITotalPassGateway>();
        checkin.SetupGet(g => g.IsConfigured).Returns(true);
        _point.TotalPassConnectedAt = DateTime.UtcNow;
        _point.TotalPassBookingsConnectedAt = DateTime.UtcNow;
        var service = new CheckinPointService(_points, Mock.Of<IWellhubBookingGateway>(), new FakeCurrentTenantContext { TenantId = TenantId }, checkin.Object, _totalPass.Object);

        var dto = await service.DisconnectTotalPassAsync(_point.Id);

        checkin.Verify(g => g.DisconnectPlaceAsync(PlaceKey, It.IsAny<CancellationToken>()), Times.Once);
        _totalPass.Verify(g => g.UnsubscribeBookingWebhookAsync(PlaceKey, It.IsAny<CancellationToken>()), Times.Once);
        Assert.NotEqual(WebhookKey, _point.TotalPassWebhookKey);
        Assert.Null(_point.TotalPassConnectedAt);
        Assert.Null(dto.TotalPass!.BookingsConnectedAt);
        Assert.Equal(PlaceKey, _point.TotalPassPlaceApiKey); // chave fica, pra reconectar
    }

    // ---- Conectar também assina o webhook de reservas ---------------------------------------

    [Fact]
    public async Task Connect_subscribes_booking_webhook_and_reports_partial_failure()
    {
        var checkin = new Mock<ITotalPassGateway>();
        checkin.SetupGet(g => g.IsConfigured).Returns(true);
        checkin.Setup(g => g.ConnectPlaceAsync(PlaceKey, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TotalPassConnection("DVP-HML-266", "68362", "https://omniclub.run/x"));
        _totalPass.Setup(g => g.SubscribeBookingWebhookAsync(PlaceKey, CheckinPointService.TotalPassBookingWebhookPathPrefix + WebhookKey, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var service = new CheckinPointService(_points, Mock.Of<IWellhubBookingGateway>(), new FakeCurrentTenantContext { TenantId = TenantId }, checkin.Object, _totalPass.Object);

        var dto = await service.ConnectTotalPassAsync(_point.Id);
        Assert.NotNull(dto.TotalPass!.BookingsConnectedAt);

        _totalPass.Setup(g => g.SubscribeBookingWebhookAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TotalPassException("O TotalPass recusou o cadastro do webhook de reservas (HTTP 500)."));
        _point.TotalPassBookingsConnectedAt = null;

        var ex = await Assert.ThrowsAsync<ConflictException>(() => service.ConnectTotalPassAsync(_point.Id));
        Assert.Contains("Check-ins conectados", ex.Message);
        Assert.NotNull(_point.TotalPassConnectedAt); // check-in ficou conectado mesmo assim
    }
}
