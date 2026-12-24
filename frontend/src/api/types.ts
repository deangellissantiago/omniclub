export type IntegrationApp = "Wellhub" | "TotalPass";
export type CheckinStatus = "Approved" | "Rejected" | "Pending";

export interface LoginRequest {
  email: string;
  password: string;
}

export interface RegisterRequest {
  tenantName: string;
  adminName: string;
  email: string;
  password: string;
}

export interface LoginResponse {
  token: string;
  adminName: string;
  tenantId: string;
  tenantName: string;
}

export type SubscriptionStatus = "Inactive" | "Active" | "PastDue" | "Canceled";

export interface SubscriptionStatusInfo {
  status: SubscriptionStatus;
  currentPeriodEnd?: string | null;
}

export interface CheckoutSession {
  url: string;
}

export interface BillingPortalSession {
  url: string;
}

export interface Student {
  id: string;
  name: string;
  email?: string | null;
  phone?: string | null;
  document?: string | null;
  wellhubMemberId?: string | null;
  totalPassMemberId?: string | null;
  active: boolean;
  createdAt: string;
  /** Opcional — usada só pela régua de relacionamento automática (mensagem de aniversário via WhatsApp). */
  birthDate?: string | null;
}

export type UpsertStudent = Omit<Student, "id" | "createdAt">;

export interface WellhubProduct {
  productId: number;
  name: string;
  virtual: boolean;
}

/** Unidade física. Pode aceitar Wellhub, TotalPass ou os dois (`apps`). `externalId`, `products`
 * e `pricePerCheckinCents` são do Wellhub; os do TotalPass ficam em `totalPass`. */
export interface CheckinPoint {
  id: string;
  name: string;
  active: boolean;
  createdAt: string;
  apps: IntegrationApp[];
  /** Gym ID do Wellhub — vazio se a unidade não aceita Wellhub. */
  externalId: string;
  products: WellhubProduct[];
  /** Repasse do Wellhub por check-in, em centavos. Nulo = não configurado. */
  pricePerCheckinCents?: number | null;
  /** Nulo se a unidade não aceita TotalPass. A place_api_key nunca volta inteira. */
  totalPass?: TotalPassStatus | null;
}

export interface TotalPassStatus {
  hasPlaceApiKey: boolean;
  placeApiKeyHint?: string | null;
  connectedAt?: string | null;
  placeName?: string | null;
  placeId?: string | null;
  /** Repasse do TotalPass por check-in, em centavos. */
  pricePerCheckinCents?: number | null;
  /** Quando o webhook de reservas foi assinado (nulo = reservas do TotalPass não chegam). */
  bookingsConnectedAt?: string | null;
}

export interface UpsertCheckinPoint {
  name: string;
  active: boolean;
  /** Gym ID do Wellhub; vazio = não aceita Wellhub. */
  externalId?: string | null;
  pricePerCheckinCents?: number | null;
  totalPassEnabled: boolean;
  /** Vazio/omitido na edição = mantém a chave atual. */
  totalPassPlaceApiKey?: string | null;
  totalPassPricePerCheckinCents?: number | null;
}

export interface CheckinRecord {
  id: string;
  studentId?: string | null;
  studentName?: string | null;
  checkinPointId: string;
  checkinPointName?: string | null;
  app: IntegrationApp;
  occurredAt: string;
  status: CheckinStatus;
  /** Motivo informado pelo app quando a validação foi recusada (ex.: check-in expirado). */
  rejectionReason?: string | null;
}

export interface AppCount {
  app: string;
  total: number;
}

export interface DashboardSummary {
  checkinsByApp: AppCount[];
  studentsByApp: AppCount[];
  totalCheckins: number;
  totalStudents: number;
  recentCheckins: CheckinRecord[];
}

export interface StudentReportItem {
  studentId: string;
  studentName: string;
  totalCheckins: number;
  lastCheckinAt?: string | null;
}

export interface SchoolReportItem {
  checkinPointId: string;
  checkinPointName: string;
  app: string;
  totalCheckins: number;
  lastCheckinAt?: string | null;
}

export interface GeneralReport {
  totalCheckins: number;
  checkinsByApp: AppCount[];
  topStudents: StudentReportItem[];
  byCheckinPoint: SchoolReportItem[];
}

export interface DateRangeFilter {
  startDate?: string;
  endDate?: string;
}

export interface StudentEngagement {
  studentId: string;
  studentName: string;
  lastCheckinAt?: string | null;
  /** Nulo quando o aluno nunca fez check-in nenhum. */
  daysSinceLastCheckin?: number | null;
  checkinsLast30Days: number;
  avgCheckinsPerWeek: number;
}

/** Não é filtrável por período — sempre relativo a "agora" (`asOf`), ver ReportService.EngagementAsync no backend. */
export interface EngagementReport {
  students: StudentEngagement[];
  asOf: string;
}

export type WeekDay = "Sunday" | "Monday" | "Tuesday" | "Wednesday" | "Thursday" | "Friday" | "Saturday";

export interface PeakHourCell {
  dayOfWeek: WeekDay;
  hour: number;
  totalCheckins: number;
}

export interface PeakHoursReport {
  cells: PeakHourCell[];
}

export type BookingStatus = "Requested" | "Confirmed" | "Rejected" | "Canceled" | "LateCanceled";

/** Categoria de aula sincronizada com a Booking API do Wellhub. `externalId` nulo = ainda não
 * existe do lado do Wellhub (criação falhou ou foi feita sem integração configurada). */
/** Aula. Pode ser publicada no Wellhub (`productId`, `externalId` = categoria lá) e/ou no
 * TotalPass (`totalPassPlanId`, `instructor`). */
export interface WellhubClass {
  id: string;
  checkinPointId: string;
  name: string;
  description?: string | null;
  productId: number;
  externalId?: string | null;
  active: boolean;
  publishWellhub: boolean;
  publishTotalPass: boolean;
  totalPassPlanId?: number | null;
  instructor?: string | null;
}

export interface CreateClassRequest {
  checkinPointId: string;
  name: string;
  description?: string | null;
  productId?: number | null;
  publishWellhub: boolean;
  publishTotalPass: boolean;
  totalPassPlanId?: number | null;
  instructor?: string | null;
}

export interface TotalPassPlan {
  id: number;
  name: string;
  code?: string | null;
}

/** Horário. Campos sem prefixo = Wellhub; `totalPass*` = TotalPass (cada app tem suas vagas). */
export interface ClassSlot {
  id: string;
  classId: string;
  startsAt: string;
  endsAt: string;
  capacity: number;
  bookedCount: number;
  externalId?: string | null;
  totalPassCapacity: number;
  totalPassBookedCount: number;
  totalPassOccurrenceUuid?: string | null;
}

export interface CreateSlotRequest {
  startsAt: string;
  endsAt: string;
  /** Vagas Wellhub. */
  capacity: number;
  /** Vagas TotalPass. */
  totalPassCapacity: number;
}

export interface BookingListItem {
  id: string;
  status: BookingStatus;
  requestedAt: string;
  respondedAt?: string | null;
  studentId?: string | null;
  studentName?: string | null;
  gympassId: string;
  classId?: string | null;
  className?: string | null;
  checkinPointId?: string | null;
  checkinPointName?: string | null;
  slotStartsAt?: string | null;
  app: IntegrationApp;
}

/** Resultado de "Sincronizar reservas TotalPass". */
export interface TotalPassBookingSyncResult {
  from: string;
  to: string;
  points: number;
  /** Reservas que o TotalPass devolveu no período. */
  found: number;
  /** Registradas agora (o webhook não tinha entregado). */
  created: number;
  /** Canceladas lá e atualizadas aqui. */
  canceled: number;
  /** De aulas que não foram criadas pelo OmniClub. */
  ignored: number;
  errors: string[];
}

export interface BookingStatusCount {
  status: BookingStatus;
  total: number;
}

export interface AttendanceReport {
  totalBookings: number;
  byStatus: BookingStatusCount[];
  occupancyRate: number;
  noShowRate: number;
}

export interface GrowthPeriod {
  periodStart: string;
  newStudents: number;
}

export interface GrowthReport {
  groupBy: "week" | "month";
  periods: GrowthPeriod[];
}

export interface RevenuePerPoint {
  checkinPointId: string;
  checkinPointName: string;
  app: string;
  approvedCheckins: number;
  pricePerCheckinCents?: number | null;
  /** Nulo quando o ponto não tem valor configurado — nunca é uma estimativa "chutada". */
  estimatedRevenueCents?: number | null;
}

/** Conciliação de repasse Wellhub/TotalPass — o diferencial que só o OmniClub calcula. */
export interface RevenueReport {
  totalApprovedCheckins: number;
  totalEstimatedRevenueCents?: number | null;
  byPoint: RevenuePerPoint[];
  pointsWithoutPriceConfigured: number;
}

export interface AppPenetrationItem {
  app: string;
  activeStudents: number;
  percent: number;
}

/** Não é filtrável por período — sempre "a foto de agora" (mesma filosofia do EngagementReport). */
export interface AppPenetrationReport {
  totalActiveStudents: number;
  items: AppPenetrationItem[];
}

export interface SchoolRankingItem {
  checkinPointId: string;
  checkinPointName: string;
  app: string;
  totalCheckins: number;
  previousPeriodCheckins: number;
  /** Nulo quando o período anterior não teve nenhum check-in ("novo" na UI, não 0%/infinito). */
  changePercent?: number | null;
}

export interface SchoolRankingReport {
  periodStart: string;
  periodEnd: string;
  items: SchoolRankingItem[];
}

/** Webhook de saída do OmniClub (avisa o sistema do clube a cada check-in aprovado). */
export interface OutboundWebhookSettings {
  url?: string | null;
  secret?: string | null;
  enabled: boolean;
}

export type OutboundWebhookStatus = "Pending" | "Delivered" | "Failed";

export interface OutboundWebhookDelivery {
  id: string;
  eventId: string;
  eventType: string;
  summary?: string | null;
  status: OutboundWebhookStatus;
  attempts: number;
  createdAt: string;
  lastAttemptAt?: string | null;
  nextAttemptAt?: string | null;
  deliveredAt?: string | null;
  lastStatusCode?: number | null;
  lastError?: string | null;
}

export interface OutboundWebhookTestResult {
  success: boolean;
  statusCode?: number | null;
  error?: string | null;
  payload: string;
  signature: string;
}
