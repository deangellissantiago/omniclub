using Checkin.Application.DTOs.Bookings;
using Checkin.Application.DTOs.CheckinPoints;
using Checkin.Application.Exceptions;
using Checkin.Application.Ports;
using Checkin.Application.Ports.Integrations;
using Checkin.Application.Ports.Repositories;
using Checkin.Domain.Entities;
using Checkin.Domain.Enums;

namespace Checkin.Application.UseCases.CheckinPoints;

public class CheckinPointService
{
    private readonly ICheckinPointRepository _repository;
    private readonly IWellhubBookingGateway _wellhubBookingGateway;
    private readonly ICurrentTenantContext _tenantContext;
    private readonly ITotalPassGateway? _totalPassGateway;
    private readonly ITotalPassBookingGateway? _totalPassBookingGateway;

    public CheckinPointService(
        ICheckinPointRepository repository, IWellhubBookingGateway wellhubBookingGateway, ICurrentTenantContext tenantContext,
        ITotalPassGateway? totalPassGateway = null, ITotalPassBookingGateway? totalPassBookingGateway = null)
    {
        _repository = repository;
        _wellhubBookingGateway = wellhubBookingGateway;
        _tenantContext = tenantContext;
        _totalPassGateway = totalPassGateway;
        _totalPassBookingGateway = totalPassBookingGateway;
    }

    public const string TotalPassWebhookPathPrefix = "/api/integrations/totalpass/checkins/";
    public const string TotalPassBookingWebhookPathPrefix = "/api/integrations/totalpass/bookings/";

    public async Task<IReadOnlyList<CheckinPointDto>> ListAsync(CancellationToken ct = default)
    {
        var points = await _repository.ListAsync(_tenantContext.TenantId, ct);
        return points.Select(ToDto).ToList();
    }

    public async Task<CheckinPointDto> CreateAsync(UpsertCheckinPointRequest request, CancellationToken ct = default)
    {
        var point = new CheckinPoint { TenantId = _tenantContext.TenantId };
        await ApplyAsync(point, request, ct);
        var created = await _repository.CreateAsync(point, ct);
        return ToDto(created);
    }

    public async Task<CheckinPointDto> UpdateAsync(string id, UpsertCheckinPointRequest request, CancellationToken ct = default)
    {
        var point = await _repository.GetByIdAsync(_tenantContext.TenantId, id, ct)
            ?? throw new NotFoundException("Ponto de check-in não encontrado.");

        await ApplyAsync(point, request, ct);
        await _repository.UpdateAsync(point, ct);
        return ToDto(point);
    }

    /// <summary>Aplica o formulário na unidade: dados gerais + cada integração (Wellhub pelo Gym
    /// ID, TotalPass pela chave da unidade), validando que pelo menos uma fica ativa.</summary>
    private async Task ApplyAsync(CheckinPoint point, UpsertCheckinPointRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
            throw new ArgumentException("Informe o nome da unidade.");

        var gymId = request.ExternalId?.Trim() ?? string.Empty;
        if (gymId.Length > 0 && gymId != point.ExternalId)
        {
            var existing = await _repository.GetByWellhubGymIdAsync(gymId, ct);
            if (existing is not null && existing.Id != point.Id)
                throw new ConflictException("Já existe uma unidade cadastrada com este Gym ID do Wellhub.");
        }

        var placeKey = request.TotalPassPlaceApiKey?.Trim();
        if (request.TotalPassEnabled && string.IsNullOrEmpty(placeKey) && string.IsNullOrWhiteSpace(point.TotalPassPlaceApiKey))
            throw new ArgumentException("Informe a chave da unidade no TotalPass (place_api_key).");
        if (gymId.Length == 0 && !request.TotalPassEnabled)
            throw new ArgumentException("Ative pelo menos um app: informe o Gym ID do Wellhub e/ou a chave do TotalPass.");

        point.Name = request.Name.Trim();
        point.Active = request.Active;
        point.ExternalId = gymId;
        point.PricePerCheckinCents = gymId.Length > 0 ? request.PricePerCheckinCents : null;
        if (gymId.Length == 0) point.Products = new();

        if (!request.TotalPassEnabled)
        {
            // Desligar o TotalPass: tenta tirar os webhooks de lá; de qualquer forma, sem chave da
            // URL, o que ficar cadastrado passa a receber 404.
            if (IsTotalPassConnected(point)) await TryRemoveTotalPassWebhooksAsync(point.TotalPassPlaceApiKey!, ct);
            point.TotalPassPlaceApiKey = null;
            point.TotalPassWebhookKey = null;
            point.TotalPassConnectedAt = null;
            point.TotalPassPlaceName = null;
            point.TotalPassPlaceId = null;
            point.TotalPassPricePerCheckinCents = null;
            point.TotalPassBookingsConnectedAt = null;
            return;
        }

        point.TotalPassPricePerCheckinCents = request.TotalPassPricePerCheckinCents;
        point.TotalPassWebhookKey ??= NewWebhookKey();
        if (!string.IsNullOrEmpty(placeKey) && placeKey != point.TotalPassPlaceApiKey)
        {
            // Chave nova (ou trocada) → precisa reconectar: a conexão anterior era da chave antiga,
            // cujos webhooks saem do TotalPass (melhor esforço).
            if (IsTotalPassConnected(point)) await TryRemoveTotalPassWebhooksAsync(point.TotalPassPlaceApiKey!, ct);
            point.TotalPassPlaceApiKey = placeKey;
            point.TotalPassConnectedAt = null;
            point.TotalPassBookingsConnectedAt = null;
        }
    }

    /// <summary>
    /// "Conectar ao TotalPass": autentica a unidade com a place_api_key dela + a chave de
    /// integrador do OmniClub e cadastra no TotalPass a URL de webhook desta unidade. Pode ser
    /// repetido sem efeito colateral (atualiza a URL em vez de duplicar). Guarda o id e o nome da
    /// unidade no TotalPass, pra conferência.
    /// </summary>
    public async Task<CheckinPointDto> ConnectTotalPassAsync(string id, CancellationToken ct = default)
    {
        var point = await _repository.GetByIdAsync(_tenantContext.TenantId, id, ct)
            ?? throw new NotFoundException("Ponto de check-in não encontrado.");
        if (!point.AcceptsTotalPass())
            throw new ArgumentException("Ative o TotalPass nesta unidade e informe a chave dela (place_api_key) antes de conectar.");
        if (_totalPassGateway is null || !_totalPassGateway.IsConfigured)
            throw new ConflictException("Integração TotalPass não configurada no servidor (falta a chave de integrador do OmniClub).");

        point.TotalPassWebhookKey ??= NewWebhookKey();

        TotalPassConnection connection;
        try
        {
            connection = await _totalPassGateway.ConnectPlaceAsync(point.TotalPassPlaceApiKey!, TotalPassWebhookPathPrefix + point.TotalPassWebhookKey, ct);
        }
        catch (TotalPassException ex)
        {
            throw new ConflictException(ex.Message);
        }

        point.TotalPassConnectedAt = DateTime.UtcNow;
        point.TotalPassPlaceName = connection.PlaceName;
        if (!string.IsNullOrWhiteSpace(connection.PlaceId)) point.TotalPassPlaceId = connection.PlaceId;

        // Webhook de reservas (API "Booking - New", outro host). Falha aqui não desfaz o check-in
        // já conectado: grava o que deu certo e avisa.
        string? bookingError = null;
        if (_totalPassBookingGateway is { IsConfigured: true })
        {
            try
            {
                await _totalPassBookingGateway.SubscribeBookingWebhookAsync(point.TotalPassPlaceApiKey!, TotalPassBookingWebhookPathPrefix + point.TotalPassWebhookKey, ct);
                point.TotalPassBookingsConnectedAt = DateTime.UtcNow;
            }
            catch (TotalPassException ex)
            {
                bookingError = ex.Message;
            }
        }

        await _repository.UpdateAsync(point, ct);
        if (bookingError is not null)
            throw new ConflictException($"Check-ins conectados, mas as reservas não: {bookingError} Tente \"Reconectar\" em instantes.");
        return ToDto(point);
    }

    /// <summary>
    /// "Desconectar do TotalPass": remove da unidade, no TotalPass, o webhook de check-in
    /// (DELETE /partner/webhook/delete/CHECKIN) e o de reservas (DELETE /partner/webhook), e troca
    /// a chave secreta da URL — se algo continuar cadastrado lá, passa a receber 404. A chave da
    /// unidade fica salva, pra reconectar depois com um clique.
    /// </summary>
    public async Task<CheckinPointDto> DisconnectTotalPassAsync(string id, CancellationToken ct = default)
    {
        var point = await _repository.GetByIdAsync(_tenantContext.TenantId, id, ct)
            ?? throw new NotFoundException("Ponto de check-in não encontrado.");
        if (!point.AcceptsTotalPass())
            throw new ArgumentException("Esta unidade não tem o TotalPass ativo.");
        if (_totalPassGateway is null || !_totalPassGateway.IsConfigured)
            throw new ConflictException("Integração TotalPass não configurada no servidor (falta a chave de integrador do OmniClub).");

        var errors = new List<string>();
        try
        {
            await _totalPassGateway.DisconnectPlaceAsync(point.TotalPassPlaceApiKey!, ct);
        }
        catch (Exception ex) when (ex is TotalPassException or HttpRequestException or TaskCanceledException)
        {
            errors.Add(ex.Message);
        }
        if (_totalPassBookingGateway is { IsConfigured: true })
        {
            try
            {
                await _totalPassBookingGateway.UnsubscribeBookingWebhookAsync(point.TotalPassPlaceApiKey!, ct);
            }
            catch (Exception ex) when (ex is TotalPassException or HttpRequestException or TaskCanceledException)
            {
                errors.Add(ex.Message);
            }
        }

        // Mesmo com erro lá, a URL antiga para de funcionar aqui.
        point.TotalPassWebhookKey = NewWebhookKey();
        point.TotalPassConnectedAt = null;
        point.TotalPassBookingsConnectedAt = null;
        await _repository.UpdateAsync(point, ct);

        if (errors.Count > 0)
            throw new ConflictException($"Desconectado do lado do OmniClub, mas o TotalPass não confirmou a remoção: {string.Join(" ", errors)}");
        return ToDto(point);
    }

    private static bool IsTotalPassConnected(CheckinPoint point) =>
        point.AcceptsTotalPass() && (point.TotalPassConnectedAt is not null || point.TotalPassBookingsConnectedAt is not null);

    /// <summary>Remove os webhooks da unidade no TotalPass sem deixar falha lá impedir a operação
    /// daqui (excluir/desligar a unidade) — a troca da chave da URL já corta o tráfego.</summary>
    private async Task TryRemoveTotalPassWebhooksAsync(string placeApiKey, CancellationToken ct)
    {
        if (_totalPassGateway is { IsConfigured: true })
        {
            try { await _totalPassGateway.DisconnectPlaceAsync(placeApiKey, ct); }
            catch (Exception ex) when (ex is TotalPassException or HttpRequestException or TaskCanceledException) { }
        }
        if (_totalPassBookingGateway is { IsConfigured: true })
        {
            try { await _totalPassBookingGateway.UnsubscribeBookingWebhookAsync(placeApiKey, ct); }
            catch (Exception ex) when (ex is TotalPassException or HttpRequestException or TaskCanceledException) { }
        }
    }

    private static string NewWebhookKey() => Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

    public async Task DeleteAsync(string id, CancellationToken ct = default)
    {
        var point = await _repository.GetByIdAsync(_tenantContext.TenantId, id, ct);
        if (point is not null && IsTotalPassConnected(point)) await TryRemoveTotalPassWebhooksAsync(point.TotalPassPlaceApiKey!, ct);

        var deleted = await _repository.DeleteAsync(_tenantContext.TenantId, id, ct);
        if (!deleted) throw new NotFoundException("Ponto de check-in não encontrado.");
    }

    /// <summary>Busca os produtos (planos/tipos de acesso) reais deste ponto no Wellhub
    /// (GET /setup/v1/gyms/:gym_id/products) e vincula ao cadastro, pra ficarem visíveis sem
    /// precisar buscar de novo toda vez — usados depois para criar categorias de aula
    /// (WellhubClass.ProductId).</summary>
    public async Task<CheckinPointDto> SyncProductsAsync(string id, CancellationToken ct = default)
    {
        var point = await _repository.GetByIdAsync(_tenantContext.TenantId, id, ct)
            ?? throw new NotFoundException("Ponto de check-in não encontrado.");

        if (!point.AcceptsWellhub())
            throw new ArgumentException("Esta unidade não tem Gym ID do Wellhub — informe-o antes de buscar produtos.");

        if (!_wellhubBookingGateway.IsConfigured)
        {
            throw new ArgumentException("Integração Wellhub não configurada (Wellhub:ApiKey ausente) — não é possível buscar produtos agora.");
        }

        var products = await _wellhubBookingGateway.ListProductsAsync(point.ExternalId, ct)
            ?? throw new ArgumentException($"Não foi possível buscar os produtos do Wellhub para o ponto '{point.Name}' agora (ver logs do backend para o motivo).");

        point.Products = products.Select(p => new WellhubProductRef { ProductId = p.ProductId, Name = p.Name, Virtual = p.Virtual }).ToList();
        await _repository.UpdateAsync(point, ct);

        return ToDto(point);
    }

    private static CheckinPointDto ToDto(CheckinPoint p) => new(
        p.Id, p.Name, p.Active, p.CreatedAt, p.Apps(),
        p.ExternalId,
        p.Products.Select(pr => new WellhubProductDto(pr.ProductId, pr.Name, pr.Virtual)).ToList(),
        p.PricePerCheckinCents,
        p.AcceptsTotalPass()
            ? new TotalPassStatusDto(
                true,
                p.TotalPassPlaceApiKey is { Length: > 4 } k ? "…" + k[^4..] : null,
                p.TotalPassConnectedAt,
                p.TotalPassPlaceName,
                p.TotalPassPlaceId,
                p.TotalPassPricePerCheckinCents,
                p.TotalPassBookingsConnectedAt)
            : null);
}
