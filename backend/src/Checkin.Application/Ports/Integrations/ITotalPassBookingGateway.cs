using Checkin.Application.UseCases.Students;

namespace Checkin.Application.Ports.Integrations;

/// <summary>
/// Porta de saída para a API de reservas do TotalPass ("Booking - New", host
/// booking-api.totalpass.com — autenticação própria, mesmas chaves do check-in). Usamos o modelo
/// de <b>ocorrência avulsa</b> (POST /partner/event-occurrence): um horário do OmniClub = uma
/// ocorrência lá, igual ao "um horário de cada vez" da agenda do Wellhub.
/// </summary>
public interface ITotalPassBookingGateway
{
    bool IsConfigured { get; }

    /// <summary>GET /partner/plans — planos da unidade (o planId é obrigatório pra criar aula).</summary>
    Task<IReadOnlyList<TotalPassPlan>> ListPlansAsync(string placeApiKey, CancellationToken ct = default);

    /// <summary>POST /partner/event-occurrence. Nulo se o TotalPass recusar/falhar (o horário fica
    /// pendente e sobe de novo pelo "Sincronizar") — o motivo vai para o log.</summary>
    Task<TotalPassOccurrence?> CreateOccurrenceAsync(string placeApiKey, TotalPassOccurrenceRequest request, CancellationToken ct = default);

    /// <summary>POST /partner/webhook/subscribe — URL (no endereço público do OmniClub) que recebe
    /// as reservas da unidade — e PUT /partner/places/update-configs com
    /// <c>hasSlotConfirmation=false</c>: o OmniClub não confirma reserva a reserva (o TotalPass
    /// controla a lotação), e com a flag ligada as reservas expirariam sem confirmação em 5 min.
    /// Lança <see cref="TotalPassException"/> se falhar.</summary>
    Task SubscribeBookingWebhookAsync(string placeApiKey, string webhookPath, CancellationToken ct = default);

    /// <summary>DELETE /partner/webhook — para de receber reservas da unidade ("Desconectar").</summary>
    Task UnsubscribeBookingWebhookAsync(string placeApiKey, CancellationToken ct = default);

    /// <summary>PUT /partner/event-occurrence/{uuid}/slot — muda o total de vagas TotalPass de um
    /// horário já publicado. O TotalPass recusa (422) baixar abaixo das reservas ativas; a recusa vem
    /// como <see cref="TotalPassException"/> com o motivo.</summary>
    Task UpdateOccurrenceSlotsAsync(string placeApiKey, string occurrenceUuid, int slots, CancellationToken ct = default);

    /// <summary>DELETE /partner/event-occurrence/{uuid} — tira o horário do TotalPass; o TotalPass
    /// cancela as reservas dele. Ocorrência que já não existe lá não é erro.</summary>
    Task DeleteOccurrenceAsync(string placeApiKey, string occurrenceUuid, CancellationToken ct = default);

    /// <summary>GET /partner/slot com <c>slotDateFrom</c>/<c>slotDateTo</c> (no máximo 30 dias) —
    /// reservas da unidade no período, para conciliar com o que chegou pelo webhook.</summary>
    Task<IReadOnlyList<TotalPassReservation>> ListReservationsAsync(string placeApiKey, DateOnly from, DateOnly to, CancellationToken ct = default);

    /// <summary>GET /partner/slot?id= — uma reserva. Nulo se não existir.</summary>
    Task<TotalPassReservation?> GetReservationAsync(string placeApiKey, string slotId, CancellationToken ct = default);

    /// <summary>DELETE /partner/slot/{slotId} — cancela a reserva do aluno no TotalPass. Reserva já
    /// cancelada não é erro.</summary>
    Task CancelReservationAsync(string placeApiKey, string slotId, CancellationToken ct = default);

    /// <summary>PUT na <c>slot.confirmation_url</c> do webhook com <c>{"state":"confirmed"|"denied"}</c>
    /// (doc "confirmSlot"). Só tem efeito em unidade com <c>hasSlotConfirmation=true</c> — com a
    /// flag desligada (o que o "Conectar" fixa) o TotalPass responde 400 e a reserva segue
    /// confirmada por ele. O teste do portal de desenvolvedores exige essa chamada. Nunca lança:
    /// devolve se o TotalPass aceitou.</summary>
    Task<bool> ConfirmReservationAsync(string placeApiKey, string confirmationUrl, bool confirmed, string? reason = null, CancellationToken ct = default);
}

/// <summary>Uma reserva no TotalPass (GET /partner/slot).</summary>
/// <param name="SlotId"><c>_id</c> — o mesmo <c>slot.id</c> do webhook.</param>
/// <param name="Status">active, created, confirmed, expired, denied, canceled, failed…</param>
/// <param name="EventId"><c>eventId</c> numérico do evento.</param>
/// <param name="OccurrenceUuid"><c>startTimeId</c> — o eventOccurrenceUuid do horário.</param>
public record TotalPassReservation(
    string SlotId, string? Status, string? EventId, string? OccurrenceUuid, DateTime? SlotDate, TotalPassUserInfo User);

public record TotalPassPlan(long Id, string Name, string? Code);

/// <param name="StartsAtLocal">Início no horário de São Paulo (o TotalPass recebe data e hora
/// locais, com timezone "pt-BR").</param>
/// <param name="ExternalReference">Id do horário no OmniClub (ClassSlot.Id).</param>
public record TotalPassOccurrenceRequest(
    string Title, string Responsible, string? Description, int DurationMinutes, int Slots, long PlanId,
    DateTime StartsAtLocal, string ExternalReference);

public record TotalPassOccurrence(string EventId, string OccurrenceUuid);
