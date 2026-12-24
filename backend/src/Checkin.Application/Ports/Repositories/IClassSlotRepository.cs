using Checkin.Domain.Entities;

namespace Checkin.Application.Ports.Repositories;

public interface IClassSlotRepository
{
    Task<ClassSlot?> GetByIdAsync(string tenantId, string id, CancellationToken ct = default);

    /// <summary>Busca global (sem filtro de tenant) por id externo — usada pelo webhook de
    /// Booking, que recebe eventos sem contexto de tenant autenticado (mesmo padrão de
    /// ICheckinPointRepository.GetByExternalIdAsync).</summary>
    Task<ClassSlot?> GetByExternalIdAsync(string externalId, CancellationToken ct = default);

    /// <summary>Horário pelo id do evento no TotalPass, dentro do tenant (webhook de reserva).</summary>
    Task<ClassSlot?> GetByTotalPassEventIdAsync(string tenantId, string totalPassEventId, CancellationToken ct = default);

    /// <summary>Horário pelo eventOccurrenceUuid no TotalPass, dentro do tenant — é o que vem em
    /// <c>event.id</c> no webhook de reserva e em <c>startTimeId</c> no GET /partner/slot.</summary>
    Task<ClassSlot?> GetByTotalPassOccurrenceUuidAsync(string tenantId, string occurrenceUuid, CancellationToken ct = default);

    Task<IReadOnlyList<ClassSlot>> ListByClassAsync(string tenantId, string classId, CancellationToken ct = default);
    Task<ClassSlot> CreateAsync(ClassSlot slot, CancellationToken ct = default);
    Task<bool> UpdateAsync(ClassSlot slot, CancellationToken ct = default);
}
