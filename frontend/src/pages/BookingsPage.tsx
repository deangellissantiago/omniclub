import { useCallback, useEffect, useState } from "react";
import { cancelBooking, listBookings, syncTotalPassBookings } from "../api/bookings";
import { listCheckinPoints } from "../api/checkinPoints";
import type { BookingListItem } from "../api/types";
import { extractErrorMessage } from "../api/client";
import { DateRangeFilter } from "../components/DateRangeFilter";
import { AppBadge, Avatar, BookingStatusBadge, TableEmpty } from "../components/ui";

function formatDateTime(value?: string | null): string {
  return value ? new Date(value).toLocaleString("pt-BR") : "-";
}

export function BookingsPage() {
  const [bookings, setBookings] = useState<BookingListItem[]>([]);
  const [startDate, setStartDate] = useState("");
  const [endDate, setEndDate] = useState("");
  const [error, setError] = useState<string | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [hasTotalPass, setHasTotalPass] = useState(false);
  const [busy, setBusy] = useState(false);

  const refresh = useCallback(
    () => listBookings({ startDate: startDate || undefined, endDate: endDate || undefined }).then(setBookings),
    [startDate, endDate]);

  useEffect(() => {
    refresh().catch((err) => setError(extractErrorMessage(err)));
  }, [refresh]);

  useEffect(() => {
    listCheckinPoints()
      .then((points) => setHasTotalPass(points.some((p) => p.apps.includes("TotalPass"))))
      .catch(() => setHasTotalPass(false));
  }, []);

  async function run(action: () => Promise<void>) {
    setError(null);
    setNotice(null);
    setBusy(true);
    try {
      await action();
    } catch (err) {
      setError(extractErrorMessage(err));
    } finally {
      setBusy(false);
    }
  }

  function handleSyncTotalPass() {
    run(async () => {
      const r = await syncTotalPassBookings();
      await refresh();
      const period = `${new Date(r.from + "T12:00").toLocaleDateString("pt-BR")} a ${new Date(r.to + "T12:00").toLocaleDateString("pt-BR")}`;
      const summary = r.created === 0 && r.canceled === 0
        ? `Tudo em dia: ${r.found} reserva(s) no TotalPass de ${period}, nenhuma faltando aqui.`
        : `${r.created} reserva(s) registrada(s) e ${r.canceled} cancelada(s) a partir do TotalPass (${period}).`;
      const ignored = r.ignored > 0 ? ` ${r.ignored} de aulas criadas fora do OmniClub foram ignoradas.` : "";
      setNotice(summary + ignored);
      if (r.errors.length > 0) setError(`Algumas unidades não responderam: ${r.errors.join(" · ")}`);
    });
  }

  function handleCancel(b: BookingListItem) {
    if (!window.confirm(`Cancelar a reserva de ${b.studentName ?? "este aluno"}${b.className ? ` em "${b.className}"` : ""}? O aluno vê a reserva cancelada no app do TotalPass.`)) return;
    run(async () => {
      await cancelBooking(b.id);
      await refresh();
      setNotice("Reserva cancelada no TotalPass.");
    });
  }

  const canCancel = (b: BookingListItem) =>
    b.app === "TotalPass" && b.status === "Confirmed" && (!b.slotStartsAt || new Date(b.slotStartsAt) > new Date());

  return (
    <div>
      <div className="page-header">
        <h1>Reservas</h1>
        <p className="muted">
          Reservas feitas pelo Wellhub e pelo TotalPass nas aulas da sua agenda — confirmadas automaticamente enquanto houver vaga.
        </p>
      </div>

      <DateRangeFilter startDate={startDate} endDate={endDate} onChange={(s, e) => { setStartDate(s); setEndDate(e); }} />

      {hasTotalPass && (
        <div className="panel-toolbar">
          <span className="muted">Faltando alguma reserva do TotalPass? Busque direto na API deles (última semana e próximas 3).</span>
          <button className="btn-ghost" disabled={busy} onClick={handleSyncTotalPass}>
            {busy ? "Sincronizando..." : "Sincronizar reservas TotalPass"}
          </button>
        </div>
      )}

      {notice && <p className="notice-text">{notice}</p>}
      {error && <p className="error-text">{error}</p>}

      <section className="panel panel-table">
        <table className="data-table">
          <thead>
            <tr>
              <th>Aluno</th>
              <th>App</th>
              <th>Aula</th>
              <th>Unidade</th>
              <th>Horário da aula</th>
              <th>Reservado em</th>
              <th>Status</th>
              <th></th>
            </tr>
          </thead>
          <tbody>
            {bookings.length === 0 && (
              <TableEmpty
                colSpan={8}
                title="Nenhuma reserva encontrada para o período"
                hint="Cadastre horários em Agenda de aulas para os alunos poderem reservar pelos apps."
              />
            )}
            {bookings.map((b) => (
              <tr key={b.id}>
                <td>
                  <span className="cell-person">
                    <Avatar name={b.studentName} small />
                    <span className="cell-strong">{b.studentName ?? `${b.app} ${b.gympassId}`}</span>
                  </span>
                </td>
                <td><AppBadge app={b.app} /></td>
                <td>{b.className ?? "-"}</td>
                <td>{b.checkinPointName ?? "-"}</td>
                <td>{formatDateTime(b.slotStartsAt)}</td>
                <td>{formatDateTime(b.requestedAt)}</td>
                <td><BookingStatusBadge status={b.status} /></td>
                <td className="actions-cell">
                  {canCancel(b) && (
                    <button className="btn-link danger" disabled={busy} onClick={() => handleCancel(b)}>Cancelar</button>
                  )}
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      </section>
    </div>
  );
}
