using Checkin.Domain.Enums;

namespace Checkin.Application.DTOs.Bookings;

public record BookingDto(
    string Id,
    string SlotId,
    string? StudentId,
    string? StudentName,
    string GympassId,
    BookingStatus Status,
    DateTime RequestedAt,
    DateTime? RespondedAt);

/// <summary>Linha da tela de Reservas — a reserva já com aluno, aula, horário e unidade
/// resolvidos (ver BookingService.ListBookingsAsync).</summary>
public record BookingListItemDto(
    string Id,
    BookingStatus Status,
    DateTime RequestedAt,
    DateTime? RespondedAt,
    string? StudentId,
    string? StudentName,
    string GympassId,
    string? ClassId,
    string? ClassName,
    string? CheckinPointId,
    string? CheckinPointName,
    DateTime? SlotStartsAt,
    IntegrationApp App = IntegrationApp.Wellhub);

public record ClassDto(
    string Id, string CheckinPointId, string Name, string? Description, long ProductId, string? ExternalId, bool Active,
    bool PublishWellhub = true, bool PublishTotalPass = false, long? TotalPassPlanId = null, string? Instructor = null);

/// <summary>Campos sem prefixo = Wellhub; <c>TotalPass*</c> = TotalPass.</summary>
public record ClassSlotDto(
    string Id, string ClassId, DateTime StartsAt, DateTime EndsAt, int Capacity, int BookedCount, string? ExternalId,
    int TotalPassCapacity = 0, int TotalPassBookedCount = 0, string? TotalPassOccurrenceUuid = null);

public record TotalPassPlanDto(long Id, string Name, string? Code);

/// <summary>Produto (plano/tipo de acesso) configurado para uma unidade no Wellhub — ver
/// IWellhubBookingGateway.ListProductsAsync (GET /setup/v1/gyms/:gym_id/products).</summary>
public record WellhubProductDto(long ProductId, string Name, bool Virtual);

/// <summary>Resultado de "Sincronizar reservas TotalPass" (BookingService.SyncTotalPassBookingsAsync).</summary>
/// <param name="Found">Reservas devolvidas pelo TotalPass no período, somando as unidades.</param>
/// <param name="Created">Reservas que não tinham chegado pelo webhook e foram registradas agora.</param>
/// <param name="Canceled">Reservas que estavam confirmadas aqui e foram canceladas lá.</param>
/// <param name="Ignored">Reservas de aulas que não foram criadas pelo OmniClub.</param>
/// <param name="Errors">Unidades que o TotalPass não respondeu, com o motivo.</param>
public record TotalPassBookingSyncResultDto(
    DateOnly From, DateOnly To, int Points, int Found, int Created, int Canceled, int Ignored, IReadOnlyList<string> Errors);

/// <summary>Novo total de vagas TotalPass de um horário.</summary>
public record UpdateTotalPassCapacityRequest(int Capacity);
