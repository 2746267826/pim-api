using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Pim.Core.Ai;
using Pim.Core.Exceptions;
using Pim.Infrastructure.Auth;
using Pim.Infrastructure.Data;
using Pim.Infrastructure.Data.Entities;

namespace Pim.Infrastructure.Ai;

/// <summary>Rates have their own optimistic revision. Saving a rate never updates a model or its consent.</summary>
public sealed class AiPricingService(PimDbContext db, ICurrentUserService currentUser)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<AiModelPricingDto> GetAsync(Guid modelId, CancellationToken ct = default)
    {
        await ModelAsync(modelId, ct);
        var pricing = await db.AiModelPricing.AsNoTracking().SingleOrDefaultAsync(x => x.ModelId == modelId, ct);
        return Map(modelId, pricing);
    }

    public async Task<AiModelPricingDto> SaveAsync(Guid modelId, SaveAiModelPricingRequest request,
        CancellationToken ct = default)
    {
        var model = await ModelAsync(modelId, ct);
        if (model.Revision != request.ExpectedModelRevision) throw Stale();
        var standard = Normalize(request.Standard, model);
        var batch = Normalize(request.Batch, model);
        var pricing = await db.AiModelPricing.SingleOrDefaultAsync(x => x.ModelId == modelId, ct);
        var current = Map(modelId, pricing);
        if (current.Revision != request.ExpectedRevision) throw Stale();
        if (current.Standard == standard && current.Batch == batch) return current;
        if (pricing is null)
        {
            pricing = new AiModelPricingEntity { ModelId = modelId };
            db.AiModelPricing.Add(pricing);
        }
        pricing.StandardJson = standard is null ? null : JsonSerializer.Serialize(standard, Json);
        pricing.BatchJson = batch is null ? null : JsonSerializer.Serialize(batch, Json);
        pricing.Revision = Guid.NewGuid();
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { throw Stale(); }
        catch (DbUpdateException error) when (error.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.ForeignKeyViolation })
        {
            throw Stale();
        }
        return Map(modelId, pricing);
    }

    private async Task<AiModelProfileEntity> ModelAsync(Guid modelId, CancellationToken ct)
    {
        if (!string.Equals(currentUser.Role, "admin", StringComparison.OrdinalIgnoreCase))
            throw new DomainException(40301, "仅管理员可管理模型费率");
        return await db.AiModelProfiles.AsNoTracking().SingleOrDefaultAsync(x => x.Id == modelId, ct)
            ?? throw new DomainException(40401, "模型配置不存在");
    }

    private static AiPriceRateDto? Normalize(AiPriceRateDto? rate, AiModelProfileEntity model)
    {
        if (rate is null) return null;
        var currency = rate.Currency?.Trim().ToUpperInvariant();
        if (!AiRequestBilling.ValidCurrency(currency))
            throw new DomainException(40001, "费率币种须为三位字母代码");
        decimal?[] prices = [rate.InputPerMillion, rate.OutputPerMillion, rate.CachedInputPerMillion,
            rate.AudioInputPerMillion, rate.PerMinute];
        if (prices.Any(x => x is { } price && (price is < 0 or > 1_000_000_000m || decimal.Round(price, 6) != price)))
            throw new DomainException(40001, "单价应在 0 到 10 亿之间，最多保留六位小数");
        if (rate.Billing == AiPricingUnits.Duration)
        {
            if (!AiModelCapabilityFlags.Has(model.Capabilities, AiModelCapability.Transcription))
                throw new DomainException(40001, "仅语音转写模型支持时长计价");
            if (rate.Rounding is not (AiPricingUnits.Seconds or AiPricingUnits.RoundUpMinute))
                throw new DomainException(40001, "时长计价须选择按秒或每次向上取整至整分钟");
            if (rate.SeparateCachedInput || rate.SeparateAudioInput || prices.Take(4).Any(x => x.HasValue))
                throw new DomainException(40001, "按时长计价时请清空 Token 费率");
        }
        else if (rate.Billing != AiPricingUnits.Tokens || rate.PerMinute is not null ||
                 rate.Rounding != AiPricingUnits.Seconds ||
                 !rate.SeparateCachedInput && rate.CachedInputPerMillion is not null ||
                 !rate.SeparateAudioInput && rate.AudioInputPerMillion is not null)
            throw new DomainException(40001, "请核对计价方式与已开启的分类费率");
        return rate with { Currency = currency! };
    }

    internal static async Task<string> FreezeAsync(PimDbContext db, Guid? modelId, bool batch, CancellationToken ct)
    {
        var row = modelId is null ? null : await db.AiModelPricing.AsNoTracking()
            .SingleOrDefaultAsync(x => x.ModelId == modelId, ct);
        // Persist absence as well. A future rate must never price a previously unpriced request.
        var rate = Parse(batch ? row?.BatchJson : row?.StandardJson);
        return new AiRequestBilling(batch, row?.Revision, rate).Serialize();
    }

    internal static async Task MarkSentAsync(PimDbContext db, AiRequestLogEntity row, DateTimeOffset now,
        CancellationToken ct, bool? providerAttempted = null)
    {
        row.BillingJson ??= await FreezeAsync(db, row.ModelProfileId, false, ct);
        row.InitiatedAt ??= now;
        // Ordinary transports can still disconnect between this write and the first byte.
        // Only a durable dispatch claim (e.g. a note owner lease) can assert the attempt here.
        row.MetadataJson = Asr.AiAsrJobService.SetProviderAttemptedMetadata(row.MetadataJson, providerAttempted);
        await db.SaveChangesAsync(ct);
    }

    private static AiPriceRateDto? Parse(string? json) => json is null ? null :
        JsonSerializer.Deserialize<AiPriceRateDto>(json, Json);

    private static AiModelPricingDto Map(Guid id, AiModelPricingEntity? entity) =>
        new(id, entity?.Revision ?? Guid.Empty, Parse(entity?.StandardJson), Parse(entity?.BatchJson));

    private static DomainException Stale() => new(40901, "模型或费率已变更，请刷新核对后再保存");
}
