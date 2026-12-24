using Checkin.Application.DTOs.Bookings;
using Checkin.Application.UseCases.Bookings;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Checkin.Api.Controllers;

/// <summary>Reservas de aula recebidas dos apps (via webhook, ver BookingService) — tela
/// "Reservas". Confirmar/rejeitar é sempre automático; do TotalPass dá pra conciliar com a API
/// deles e cancelar uma reserva.</summary>
[ApiController]
[Authorize]
[Route("api/bookings")]
public class BookingsController : ControllerBase
{
    private readonly BookingService _bookingService;

    public BookingsController(BookingService bookingService) => _bookingService = bookingService;

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<BookingListItemDto>>> List(
        [FromQuery] DateTime? startDate, [FromQuery] DateTime? endDate, CancellationToken ct) =>
        Ok(await _bookingService.ListBookingsAsync(startDate, endDate, ct));

    /// <summary>Busca as reservas no TotalPass e registra/cancela o que o webhook não entregou
    /// (ver BookingService.SyncTotalPassBookingsAsync).</summary>
    [HttpPost("totalpass/sync")]
    public async Task<ActionResult<TotalPassBookingSyncResultDto>> SyncTotalPass(CancellationToken ct) =>
        Ok(await _bookingService.SyncTotalPassBookingsAsync(ct));

    /// <summary>Cancela uma reserva TotalPass, lá e aqui (ver BookingService.CancelTotalPassBookingAsync).</summary>
    [HttpPost("{id}/cancel")]
    public async Task<ActionResult<BookingDto>> Cancel(string id, CancellationToken ct) =>
        Ok(await _bookingService.CancelTotalPassBookingAsync(id, ct));
}
