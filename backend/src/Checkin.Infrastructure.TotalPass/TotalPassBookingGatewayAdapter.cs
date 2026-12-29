using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Checkin.Application.Ports.Integrations;
using UseCasesStudents = Checkin.Application.UseCases.Students;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Checkin.Infrastructure.TotalPass;

/// <summary>
/// Adapter da API de reservas do TotalPass ("Booking - New", dev.totalpass.com). Autenticação
/// própria em booking-api (mesmo POST /partner/auth e mesmas chaves do check-in, mas outro host e
/// outro token — confirmado em 2026-11-11: os dois hosts devolvem tokens diferentes).
/// </summary>
public class TotalPassBookingGatewayAdapter : ITotalPassBookingGateway
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _httpClient;
    private readonly TotalPassOptions _options;
    private readonly TotalPassTokenCache _tokens;
    private readonly ILogger<TotalPassBookingGatewayAdapter> _logger;

    public TotalPassBookingGatewayAdapter(HttpClient httpClient, IOptions<TotalPassOptions> options, TotalPassTokenCache tokens, ILogger<TotalPassBookingGatewayAdapter> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _tokens = tokens;
        _logger = logger;
    }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_options.PartnerApiKey);

    public async Task<IReadOnlyList<TotalPassPlan>> ListPlansAsync(string placeApiKey, CancellationToken ct = default)
    {
        using var response = await SendAsync(placeApiKey, HttpMethod.Get, "/partner/plans", null, ct);
        if (!response.IsSuccessStatusCode)
            throw new TotalPassException($"Não foi possível buscar os planos da unidade no TotalPass (HTTP {(int)response.StatusCode}).");

        // Real (2026-11-11): {"name","identifier","placeApiKey","Plans":[{"id","name","code",...}]}.
        var body = await response.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var list = root.ValueKind == JsonValueKind.Array ? root
            : root.TryGetProperty("Plans", out var p) || root.TryGetProperty("plans", out p) ? p : default;
        if (list.ValueKind != JsonValueKind.Array) return Array.Empty<TotalPassPlan>();

        return list.EnumerateArray()
            .Where(x => x.TryGetProperty("id", out _) && (!x.TryGetProperty("deletedAt", out var d) || d.ValueKind == JsonValueKind.Null))
            .Select(x => new TotalPassPlan(
                x.GetProperty("id").GetInt64(),
                x.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                x.TryGetProperty("code", out var c) ? c.GetString() : null))
            .ToList();
    }

    public async Task<TotalPassOccurrence?> CreateOccurrenceAsync(string placeApiKey, TotalPassOccurrenceRequest request, CancellationToken ct = default)
    {
        // Formatos da doc: eventDate "YYYY-MM-DD", startTime "hh:mm PM" (12 h), timezone "pt-BR".
        var body = new CreateOccurrenceBody(
            Title: request.Title,
            Responsible: request.Responsible,
            Description: string.IsNullOrWhiteSpace(request.Description) ? null : request.Description,
            Duration: request.DurationMinutes,
            Slots: request.Slots,
            PlanId: request.PlanId,
            Timezone: "pt-BR",
            EventDate: request.StartsAtLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            StartTime: request.StartsAtLocal.ToString("hh:mm tt", CultureInfo.InvariantCulture),
            ExternalReference: request.ExternalReference,
            Status: "ACTIVE");

        try
        {
            using var response = await SendAsync(placeApiKey, HttpMethod.Post, "/partner/event-occurrence", JsonContent.Create(body, options: Json), ct);
            var responseBody = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("TotalPass recusou a criação da aula ({Status}): {Body}", (int)response.StatusCode, Truncate(responseBody));
                return null;
            }

            using var doc = JsonDocument.Parse(responseBody);
            var eventId = ReadString(doc.RootElement, "eventId");
            var occurrenceUuid = ReadString(doc.RootElement, "eventOccurrenceUuid") ?? ReadString(doc.RootElement, "occurrenceUuid");
            if (eventId is null || occurrenceUuid is null)
            {
                _logger.LogWarning("Resposta do TotalPass sem eventId/eventOccurrenceUuid: {Body}", Truncate(responseBody));
                return null;
            }
            return new TotalPassOccurrence(eventId, occurrenceUuid);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or TotalPassException)
        {
            _logger.LogWarning(ex, "Falha ao publicar aula no TotalPass.");
            return null;
        }
    }

    public async Task SubscribeBookingWebhookAsync(string placeApiKey, string webhookPath, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(_options.WebhookBaseUrl, UriKind.Absolute, out var baseUri) || baseUri.Scheme != Uri.UriSchemeHttps)
            throw new TotalPassException("Endereço público do OmniClub não configurado (TotalPass:WebhookBaseUrl precisa ser https).");
        var url = new Uri(new Uri(baseUri.GetLeftPart(UriPartial.Authority) + "/"), webhookPath.TrimStart('/')).ToString();

        using var response = await SendAsync(placeApiKey, HttpMethod.Post, "/partner/webhook/subscribe",
            JsonContent.Create(new SubscribeBody(url)), ct);
        if (!response.IsSuccessStatusCode)
        {
            var responseBody = await response.Content.ReadAsStringAsync(ct);
            _logger.LogWarning("TotalPass recusou o webhook de reservas ({Status}): {Body}", (int)response.StatusCode, Truncate(responseBody));
            throw new TotalPassException($"O TotalPass recusou o cadastro do webhook de reservas (HTTP {(int)response.StatusCode}).");
        }

        // O OmniClub registra as reservas que o próprio TotalPass já confirmou (modelo padrão).
        // Fixar a flag deixa isso explícito: com ela ligada, cada reserva esperaria um PUT
        // /partner/slot/confirmSlot em até 5 min e seria cancelada sem ele.
        using var config = await SendAsync(placeApiKey, HttpMethod.Put, "/partner/places/update-configs",
            JsonContent.Create(new PlaceConfigBody(false)), ct);
        if (!config.IsSuccessStatusCode)
        {
            var responseBody = await config.Content.ReadAsStringAsync(ct);
            _logger.LogWarning("TotalPass recusou hasSlotConfirmation=false ({Status}): {Body}", (int)config.StatusCode, Truncate(responseBody));
            throw new TotalPassException($"O TotalPass recusou a configuração de reservas da unidade (HTTP {(int)config.StatusCode}).");
        }
    }

    public async Task UnsubscribeBookingWebhookAsync(string placeApiKey, CancellationToken ct = default)
    {
        using var response = await SendAsync(placeApiKey, HttpMethod.Delete, "/partner/webhook", null, ct);
        if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound) return;
        await ThrowRefusedAsync(response, "a remoção do webhook de reservas", ct);
    }

    public async Task UpdateOccurrenceSlotsAsync(string placeApiKey, string occurrenceUuid, int slots, CancellationToken ct = default)
    {
        using var response = await SendAsync(placeApiKey, HttpMethod.Put, $"/partner/event-occurrence/{Uri.EscapeDataString(occurrenceUuid)}/slot",
            JsonContent.Create(new UpdateSlotsBody(slots)), ct);
        if (response.IsSuccessStatusCode) return;
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new TotalPassException("Este horário não existe mais no TotalPass.");
        await ThrowRefusedAsync(response, "a mudança de vagas", ct);
    }

    public async Task DeleteOccurrenceAsync(string placeApiKey, string occurrenceUuid, CancellationToken ct = default)
    {
        using var response = await SendAsync(placeApiKey, HttpMethod.Delete, $"/partner/event-occurrence/{Uri.EscapeDataString(occurrenceUuid)}", null, ct);
        if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound) return;
        await ThrowRefusedAsync(response, "a remoção do horário", ct);
    }

    public async Task<IReadOnlyList<TotalPassReservation>> ListReservationsAsync(string placeApiKey, DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        var query = $"?slotDateFrom={from:yyyy-MM-dd}&slotDateTo={to:yyyy-MM-dd}";
        using var response = await SendAsync(placeApiKey, HttpMethod.Get, "/partner/slot" + query, null, ct);
        if (!response.IsSuccessStatusCode) await ThrowRefusedAsync(response, "a consulta de reservas", ct);
        return ParseReservations(await response.Content.ReadAsStringAsync(ct));
    }

    public async Task<TotalPassReservation?> GetReservationAsync(string placeApiKey, string slotId, CancellationToken ct = default)
    {
        using var response = await SendAsync(placeApiKey, HttpMethod.Get, "/partner/slot?id=" + Uri.EscapeDataString(slotId), null, ct);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest) return null;
        if (!response.IsSuccessStatusCode) await ThrowRefusedAsync(response, "a consulta da reserva", ct);
        return ParseReservations(await response.Content.ReadAsStringAsync(ct)).FirstOrDefault(r => r.SlotId == slotId);
    }

    public async Task CancelReservationAsync(string placeApiKey, string slotId, CancellationToken ct = default)
    {
        using var response = await SendAsync(placeApiKey, HttpMethod.Delete, $"/partner/slot/{Uri.EscapeDataString(slotId)}", null, ct);
        if (response.IsSuccessStatusCode) return;

        var body = await response.Content.ReadAsStringAsync(ct);
        // 400 {"title":"already_canceled"} — o objetivo já está cumprido.
        if (response.StatusCode == HttpStatusCode.BadRequest && body.Contains("already_canceled", StringComparison.Ordinal)) return;
        if (body.Contains("slot_not_found", StringComparison.Ordinal))
            throw new TotalPassException("Esta reserva não existe no TotalPass.");
        _logger.LogWarning("TotalPass recusou o cancelamento da reserva {SlotId} ({Status}): {Body}", slotId, (int)response.StatusCode, Truncate(body));
        throw new TotalPassException($"O TotalPass recusou o cancelamento da reserva (HTTP {(int)response.StatusCode}){FormatMessage(body)}.");
    }

    public async Task<bool> ConfirmReservationAsync(string placeApiKey, string confirmationUrl, bool confirmed, string? reason = null, CancellationToken ct = default)
    {
        if (!IsAllowedConfirmationUrl(confirmationUrl, out var url))
        {
            _logger.LogWarning("Reserva TotalPass com confirmation_url inválida — não chamada: {Url}", Truncate(confirmationUrl));
            return false;
        }

        try
        {
            using var response = await SendAsync(placeApiKey, HttpMethod.Put, url,
                JsonContent.Create(new ConfirmSlotBody(confirmed ? "confirmed" : "denied", reason)), ct);
            if (response.IsSuccessStatusCode) return true;

            // 400 "Place doesn't allow slot confirmation" é o esperado com hasSlotConfirmation=false.
            var body = await response.Content.ReadAsStringAsync(ct);
            _logger.LogInformation("TotalPass não aceitou a confirmação da reserva ({Status}): {Body}", (int)response.StatusCode, Truncate(body));
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or TotalPassException)
        {
            _logger.LogWarning(ex, "Falha ao confirmar reserva no TotalPass.");
            return false;
        }
    }

    /// <summary>A URL vem no webhook, que não é assinado: só https em domínio do TotalPass e em
    /// caminho de confirmação (doc: <c>.../partner/slot/confirmSlot/{id}</c>; o sandbox do portal
    /// usa outro host e caminho) — evita o OmniClub virar proxy para qualquer endereço.</summary>
    public static bool IsAllowedConfirmationUrl(string confirmationUrl, out Uri url)
    {
        url = null!;
        if (!Uri.TryCreate(confirmationUrl, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || !(uri.Host == "totalpass.com" || uri.Host.EndsWith(".totalpass.com", StringComparison.OrdinalIgnoreCase))
            || !uri.AbsolutePath.Contains("confirm", StringComparison.OrdinalIgnoreCase))
            return false;
        url = uri;
        return true;
    }

    // ---- Helpers ----------------------------------------------------------------------------

    /// <summary>Resposta de GET /partner/slot: lista de
    /// <c>{"_id","status","user":{...},"eventId","startTimeId","slotDate",...}</c>.</summary>
    internal static IReadOnlyList<TotalPassReservation> ParseReservations(string body)
    {
        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return Array.Empty<TotalPassReservation>();

        var result = new List<TotalPassReservation>();
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var id = Scalar(item, "_id") ?? Scalar(item, "id");
            if (id is null) continue;

            var user = item.TryGetProperty("user", out var u) && u.ValueKind == JsonValueKind.Object ? u : default;
            string? U(string name) => user.ValueKind == JsonValueKind.Object ? Scalar(user, name) : null;

            DateTime? slotDate = Scalar(item, "slotDate") is { } raw && DateTime.TryParse(raw, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed) ? parsed : null;

            result.Add(new TotalPassReservation(
                id, Scalar(item, "status"), Scalar(item, "eventId"), Scalar(item, "startTimeId"), slotDate,
                new UseCasesStudents.TotalPassUserInfo(U("code"), U("name"), U("email"), U("phone"), U("document_number"), U("document_type"))));
        }
        return result;
    }

    private static string? Scalar(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number => value.GetRawText(),
                _ => null,
            }
            : null;

    private async Task ThrowRefusedAsync(HttpResponseMessage response, string what, CancellationToken ct)
    {
        var body = await response.Content.ReadAsStringAsync(ct);
        _logger.LogWarning("TotalPass recusou {What} ({Status}): {Body}", what, (int)response.StatusCode, Truncate(body));
        if ((int)response.StatusCode >= 500)
            throw new HttpRequestException($"TotalPass respondeu HTTP {(int)response.StatusCode} em {what}.");
        throw new TotalPassException($"O TotalPass recusou {what} (HTTP {(int)response.StatusCode}){FormatMessage(body)}.");
    }

    /// <summary>": motivo" a partir do <c>message</c> (texto ou lista) da resposta de erro.</summary>
    private static string FormatMessage(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("message", out var m)) return "";
            var text = m.ValueKind switch
            {
                JsonValueKind.String => m.GetString(),
                JsonValueKind.Array => string.Join("; ", m.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString())),
                _ => null,
            };
            return string.IsNullOrWhiteSpace(text) ? "" : ": " + Truncate(text);
        }
        catch (JsonException)
        {
            return "";
        }
    }

    /// <summary>Envia com o token da unidade; se o TotalPass responder 401 (token vencido do lado
    /// deles antes do nosso cache), autentica de novo e tenta uma vez mais.</summary>
    private Task<HttpResponseMessage> SendAsync(string placeApiKey, HttpMethod method, string path, HttpContent? content, CancellationToken ct) =>
        SendAsync(placeApiKey, method, Url(path), content, ct);

    /// <summary>Envia para uma URL absoluta. O token vem do <c>/partner/auth</c> do mesmo
    /// servidor da URL: o sandbox do portal (developers-api.totalpass.com/sandbox) tem auth
    /// própria e recusa (401) o token de booking-api — visto em 2026-12-29.</summary>
    private async Task<HttpResponseMessage> SendAsync(string placeApiKey, HttpMethod method, Uri url, HttpContent? content, CancellationToken ct)
    {
        if (!IsConfigured)
            throw new TotalPassException("Integração TotalPass não configurada no servidor (TotalPass:PartnerApiKey ausente).");

        var payload = content is null ? null : await content.ReadAsStringAsync(ct);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var authBase = AuthBaseFor(url);
            var token = _tokens.Get(CacheKey(placeApiKey, authBase)) ?? await AuthenticateAsync(placeApiKey, authBase, ct);
            var request = new HttpRequestMessage(method, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (payload is not null) request.Content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json");

            var response = await _httpClient.SendAsync(request, ct);
            if (response.StatusCode != HttpStatusCode.Unauthorized || attempt == 1) return response;

            response.Dispose();
            _tokens.Invalidate(CacheKey(placeApiKey, AuthBaseFor(url)));
        }
        throw new InvalidOperationException("inalcançável");
    }

    /// <summary>Base do servidor de uma URL da API: tudo antes de <c>/partner/</c> (ex.:
    /// <c>https://developers-api.totalpass.com/sandbox</c>); sem esse trecho, o BookingBaseUrl.</summary>
    private string AuthBaseFor(Uri url)
    {
        var full = url.GetLeftPart(UriPartial.Path);
        var i = full.IndexOf("/partner/", StringComparison.Ordinal);
        return i > 0 ? full[..i] : _options.BookingBaseUrl.TrimEnd('/');
    }

    private async Task<string> AuthenticateAsync(string placeApiKey, string authBase, CancellationToken ct)
    {
        using var response = await _httpClient.PostAsJsonAsync(new Uri(authBase + "/partner/auth"),
            new AuthRequest(placeApiKey, _options.PartnerApiKey), ct);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.BadRequest)
            throw new TotalPassException("O TotalPass recusou as chaves da unidade na API de reservas.");
        if (!response.IsSuccessStatusCode)
            throw new TotalPassException($"O TotalPass não respondeu à autenticação de reservas (HTTP {(int)response.StatusCode}).");

        var auth = await response.Content.ReadFromJsonAsync<AuthResponse>(Json, ct);
        if (string.IsNullOrWhiteSpace(auth?.Token))
            throw new TotalPassException("O TotalPass não devolveu o token de acesso da API de reservas.");

        _tokens.Set(CacheKey(placeApiKey, authBase), auth.Token);
        return auth.Token;
    }

    private string CacheKey(string placeApiKey, string authBase) =>
        string.Equals(authBase, _options.BookingBaseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)
            ? "booking|" + placeApiKey
            : "booking|" + authBase + "|" + placeApiKey;

    private static string? ReadString(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        if (element.TryGetProperty(name, out var value))
            return value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number => value.GetRawText(),
                _ => null,
            };
        // Algumas respostas da doc embrulham o objeto (ex.: {"data": {...}}) — procura um nível abaixo.
        foreach (var child in element.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.Object))
        {
            var nested = ReadString(child.Value, name);
            if (nested is not null) return nested;
        }
        return null;
    }

    private Uri Url(string path) => new(new Uri(_options.BookingBaseUrl.TrimEnd('/') + "/"), path.TrimStart('/'));

    private static string Truncate(string s) => s.Length > 300 ? s[..300] + "…" : s;

    private record AuthRequest(
        [property: JsonPropertyName("place_api_key")] string PlaceApiKey,
        [property: JsonPropertyName("partner_api_key")] string PartnerApiKey);

    private record AuthResponse(string? Token);

    private record SubscribeBody([property: JsonPropertyName("webhook_url")] string WebhookUrl);

    private record PlaceConfigBody([property: JsonPropertyName("hasSlotConfirmation")] bool HasSlotConfirmation);

    private record ConfirmSlotBody(
        [property: JsonPropertyName("state")] string State,
        [property: JsonPropertyName("reason"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason);

    private record UpdateSlotsBody([property: JsonPropertyName("slots")] int Slots);

    private record CreateOccurrenceBody(
        string Title, string Responsible,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Description,
        int Duration, int Slots, long PlanId, string Timezone, string EventDate, string StartTime,
        string ExternalReference, string Status);
}
