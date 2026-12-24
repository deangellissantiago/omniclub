import { apiClient } from "./client";
import type { BookingListItem, DateRangeFilter, TotalPassBookingSyncResult } from "./types";

export async function listBookings(filter: DateRangeFilter): Promise<BookingListItem[]> {
  const { data } = await apiClient.get<BookingListItem[]>("/bookings", { params: filter });
  return data;
}

/** Busca as reservas no TotalPass e registra/cancela aqui o que o webhook não entregou. */
export async function syncTotalPassBookings(): Promise<TotalPassBookingSyncResult> {
  const { data } = await apiClient.post<TotalPassBookingSyncResult>("/bookings/totalpass/sync");
  return data;
}

/** Cancela uma reserva do TotalPass (lá e aqui). */
export async function cancelBooking(id: string): Promise<void> {
  await apiClient.post(`/bookings/${id}/cancel`);
}
