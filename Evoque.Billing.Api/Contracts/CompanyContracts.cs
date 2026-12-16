using Evoque.Billing.Api.Domain;

namespace Evoque.Billing.Api.Contracts;

/// <summary>Filtros aceitos por `GET /api/companies`.</summary>
public sealed record ListCompaniesQuery(
    string? Search = null,
    string? Status = null,
    int? ClosingDay = null,
    bool? WithoutClosingDay = null,
    string? Source = null,
    bool? SeenInLastImport = null,
    string? AsaasLink = null);

public sealed record CreateCompanyRequest(
    string TaxId,
    string? DisplayName,
    int? ClosingDay);

public sealed record UpdateCompanyRequest(
    string DisplayName,
    int? ClosingDay,
    decimal? AmountPerMember = null);

/// <summary>Liga ou desliga a retenção de ISS da empresa nas notas fiscais.</summary>
public sealed record SetCompanyIssRetentionRequest(bool RetainsIss);

public sealed record SynchronizeCompanyAsaasSandboxRequest(string Email);

public sealed record CompanyAsaasSynchronizationResponse(
    string Environment,
    string Status,
    string? CustomerId,
    string? CustomerName,
    bool CreatedNow,
    string Message);

/// <summary>
/// Resultado da conferência do endereço do tomador no Asaas Produção.
/// Status: Complete, Incomplete, NotFound, Ambiguous ou Error.
/// </summary>
public sealed record CompanyInvoiceAddressCheckResponse(
    string TaxId,
    string DisplayName,
    string Status,
    string? CustomerId,
    IReadOnlyCollection<string> MissingFields,
    bool HasCatalogAddress,
    string Message);

public sealed record CompanyRegistryAddressResponse(
    string Street,
    string Number,
    string Complement,
    string Neighborhood,
    string City,
    string State,
    string PostalCode)
{
    public static CompanyRegistryAddressResponse? FromDomain(CompanyRegistryAddress? registryAddress)
    {
        return registryAddress is null
            ? null
            : new CompanyRegistryAddressResponse(
                registryAddress.Street,
                registryAddress.Number,
                registryAddress.Complement,
                registryAddress.Neighborhood,
                registryAddress.City,
                registryAddress.State,
                registryAddress.PostalCode);
    }
}

/// <summary>
/// Empresa do catálogo reunida com a agenda atual. `ClosingDay` é o dia em que
/// o período de serviço fecha — 02, 18, 20 ou 25 — e não o vencimento do boleto,
/// que é definido por lote. É nulo enquanto nenhum dia foi configurado.
/// </summary>
public sealed record CompanyResponse(
    string TaxId,
    string FormattedTaxId,
    string DisplayName,
    string? EvoName,
    string? LegalName,
    string? TradeName,
    string? RegistrationStatus,
    CompanyRegistryAddressResponse? RegistryAddress,
    string RegistryLookupStatus,
    DateTimeOffset? RegistryLastCheckedAt,
    bool IsActive,
    string Source,
    int MemberCount,
    DateTimeOffset? FirstSeenAt,
    DateTimeOffset? LastSeenAt,
    bool SeenInLastImport,
    bool RequiresReviewAfterReappearing,
    int? ClosingDay,
    bool HasActiveSchedule,
    string? AsaasSandboxCustomerId,
    string? AsaasProductionCustomerId,
    bool RetainsIss,
    DateTimeOffset UpdatedAt,
    string UpdatedBy,
    decimal? AmountPerMember)
{
    public static CompanyResponse FromDomain(
        Company company,
        CompanyBillingSchedule? companyBillingSchedule,
        Guid? latestImportId,
        int? corporateMemberCount = null)
    {
        return new CompanyResponse(
            company.TaxId,
            CompanyTaxId.Format(company.TaxId),
            company.DisplayName,
            company.EvoName,
            company.LegalName,
            company.TradeName,
            company.RegistrationStatus,
            CompanyRegistryAddressResponse.FromDomain(company.RegistryAddress),
            company.RegistryLookupStatus.ToString(),
            company.RegistryLastCheckedAt,
            company.IsActive,
            company.Source.ToString(),
            corporateMemberCount ?? company.LastImportedMemberCount,
            company.FirstSeenAt,
            company.LastSeenAt,
            company.WasSeenInImport(latestImportId),
            company.RequiresReviewAfterReappearing,
            companyBillingSchedule?.ClosingDay,
            companyBillingSchedule?.IsActive ?? false,
            company.AsaasSandboxCustomerId,
            company.AsaasProductionCustomerId,
            company.RetainsIss,
            company.UpdatedAt,
            company.UpdatedBy,
            company.AmountPerMember);
    }
}

/// <summary>Uma prévia de faturamento já criada para a empresa.</summary>
public sealed record CompanyBillingHistoryEntryResponse(
    Guid BillingDraftId,
    Guid BillingPeriodId,
    string Status,
    int Version,
    int ItemCount,
    decimal TotalAmount,
    string? AsaasPaymentId,
    DateTimeOffset? ApprovedAt,
    DateTimeOffset CreatedAt)
{
    public static CompanyBillingHistoryEntryResponse FromDomain(BillingDraft billingDraft)
    {
        return new CompanyBillingHistoryEntryResponse(
            billingDraft.Id,
            billingDraft.BillingPeriodId,
            billingDraft.Status.ToString(),
            billingDraft.Version,
            billingDraft.Items.Count,
            billingDraft.TotalAmount,
            billingDraft.AsaasPaymentId,
            billingDraft.ApprovedAt,
            billingDraft.CreatedAt);
    }
}
