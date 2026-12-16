using Evoque.Billing.Api.Domain;

namespace Evoque.Billing.Api.Integrations.Asaas;

public interface IAsaasCustomerGateway
{
    Task<AsaasCustomerPage> ListAsync(
        string? searchTerm,
        int offset,
        int limit,
        CancellationToken cancellationToken);

    Task<AsaasCustomerLookupResult> FindByTaxIdAsync(
        AsaasEnvironment asaasEnvironment,
        string taxId,
        CancellationToken cancellationToken);

    Task<AsaasCustomer> CreateSandboxAsync(
        string name,
        string taxId,
        string email,
        CompanyRegistryAddress? registryAddress,
        CancellationToken cancellationToken);

    /// <summary>
    /// Preenche o endereço de um cliente de teste já existente. Só Sandbox: em
    /// Produção o cadastro do cliente é do Asaas e nunca é alterado por aqui.
    /// </summary>
    Task UpdateSandboxAddressAsync(
        string customerId,
        CompanyRegistryAddress registryAddress,
        CancellationToken cancellationToken);
}

public sealed record AsaasCustomerPage(
    IReadOnlyCollection<AsaasCustomer> Customers,
    bool HasMore,
    int TotalCount);

public sealed record AsaasCustomer(
    string Id,
    string Name,
    string? TaxId,
    string? Email,
    string? AdditionalEmails,
    string? Address = null,
    string? AddressNumber = null,
    string? Province = null,
    string? PostalCode = null)
{
    /// <summary>
    /// Campos que a NFS-e exige do tomador e que estão vazios no cadastro do
    /// Asaas. Sem eles a nota é recusada com "Endereço do cliente incompleto"
    /// ou "CEP do cliente é inválido". A cidade vem do CEP.
    /// </summary>
    public IReadOnlyList<string> MissingInvoiceAddressFields()
    {
        var missingFields = new List<string>();
        if (string.IsNullOrWhiteSpace(Address))
        {
            missingFields.Add("logradouro");
        }

        if (string.IsNullOrWhiteSpace(AddressNumber))
        {
            missingFields.Add("número");
        }

        if (string.IsNullOrWhiteSpace(Province))
        {
            missingFields.Add("bairro");
        }

        if ((PostalCode ?? string.Empty).Count(char.IsAsciiDigit) != 8)
        {
            missingFields.Add("CEP");
        }

        return missingFields;
    }
}

public enum AsaasCustomerLookupStatus
{
    NotFound,
    Found,
    Ambiguous,
}

public sealed record AsaasCustomerLookupResult(
    AsaasCustomerLookupStatus Status,
    AsaasCustomer? Customer,
    int MatchCount)
{
    public static AsaasCustomerLookupResult NotFound()
        => new(AsaasCustomerLookupStatus.NotFound, null, 0);

    public static AsaasCustomerLookupResult Found(AsaasCustomer customer)
        => new(AsaasCustomerLookupStatus.Found, customer, 1);

    public static AsaasCustomerLookupResult Ambiguous(int matchCount)
        => new(AsaasCustomerLookupStatus.Ambiguous, null, matchCount);
}
