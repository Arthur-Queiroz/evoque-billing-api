using System.Net.Mail;
using Evoque.Billing.Api.Contracts;
using Evoque.Billing.Api.Domain;
using Evoque.Billing.Api.Integrations.Asaas;
using Evoque.Billing.Api.Repositories;

namespace Evoque.Billing.Api.Services;

/// <summary>
/// Resolve os vínculos entre o catálogo interno e o Asaas pelo CNPJ.
///
/// Sandbox pode criar um cliente de teste quando ele ainda não existe.
/// Produção é deliberadamente somente leitura: o serviço apenas localiza um
/// cliente já existente e persiste o vínculo interno.
/// </summary>
public sealed class CompanyAsaasSynchronizationService(
    ICompanyRepository companyRepository,
    IAsaasCustomerGateway asaasCustomerGateway,
    IAuditLogRepository auditLogRepository)
{
    public async Task<CompanyAsaasSynchronizationResponse> SynchronizeSandboxAsync(
        string taxId,
        SynchronizeCompanyAsaasSandboxRequest request,
        string operatorId,
        CancellationToken cancellationToken)
    {
        var company = await RequireCompanyAsync(taxId, cancellationToken);
        var email = request.Email?.Trim();
        if (!MailAddress.TryCreate(email, out _))
        {
            throw new ValidationException("O e-mail controlado do cliente Sandbox é inválido.");
        }

        var lookupResult = await asaasCustomerGateway.FindByTaxIdAsync(
            AsaasEnvironment.Sandbox,
            company.TaxId,
            cancellationToken);
        if (lookupResult.Status == AsaasCustomerLookupStatus.Ambiguous)
        {
            throw new ConflictException(
                $"Foram encontrados {lookupResult.MatchCount} clientes Sandbox para o CNPJ "
                + $"{CompanyTaxId.Format(company.TaxId)}.");
        }

        var createdNow = false;
        var addressFilled = false;
        var customer = lookupResult.Customer;
        if (customer is not null
            && company.RegistryAddress is not null
            && customer.MissingInvoiceAddressFields().Count > 0)
        {
            // Espelhos criados antes de o endereço ser enviado na criação ficaram
            // só com nome, CNPJ e e-mail, e a nota simulada deles é recusada.
            // Completar aqui torna a simulação possível sem recriar o cliente.
            await asaasCustomerGateway.UpdateSandboxAddressAsync(
                customer.Id,
                company.RegistryAddress,
                cancellationToken);
            addressFilled = true;
            await auditLogRepository.AddAsync(
                AuditLog.Create(
                    "company.asaas-sandbox-address-filled",
                    operatorId,
                    DateTimeOffset.UtcNow,
                    null,
                    null,
                    $"Endereço do catálogo enviado ao cliente Sandbox {customer.Id} de "
                    + $"{CompanyTaxId.Format(company.TaxId)}."),
                cancellationToken);
        }

        if (customer is null)
        {
            customer = await asaasCustomerGateway.CreateSandboxAsync(
                company.DisplayName,
                company.TaxId,
                email!,
                company.RegistryAddress,
                cancellationToken);
            createdNow = true;
        }

        await LinkCustomerAsync(
            company,
            AsaasEnvironment.Sandbox,
            customer,
            operatorId,
            createdNow,
            cancellationToken);
        return new CompanyAsaasSynchronizationResponse(
            AsaasEnvironment.Sandbox.ToString(),
            "Linked",
            customer.Id,
            customer.Name,
            createdNow,
            createdNow
                ? "Cliente de teste criado no Sandbox e vinculado automaticamente."
                : addressFilled
                    ? "Cliente de teste localizado pelo CNPJ, vinculado e com o endereço do catálogo preenchido."
                    : "Cliente de teste localizado pelo CNPJ e vinculado automaticamente.");
    }

    /// <summary>
    /// Confere, no Asaas Produção, se o cliente de cada empresa ativa tem o
    /// endereço que a NFS-e exige. Somente leitura: nada é criado nem alterado
    /// no Asaas, e o resultado não é gravado. Serve para descobrir, antes de
    /// ligar a emissão, quais notas seriam recusadas por endereço incompleto.
    /// </summary>
    public async Task<IReadOnlyCollection<CompanyInvoiceAddressCheckResponse>> CheckProductionInvoiceAddressesAsync(
        CancellationToken cancellationToken)
    {
        var companies = (await companyRepository.ListAsync(cancellationToken))
            .Where(company => company.IsActive)
            .OrderBy(company => company.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();

        var results = new List<CompanyInvoiceAddressCheckResponse>(companies.Length);
        foreach (var company in companies)
        {
            results.Add(await CheckProductionInvoiceAddressAsync(company, cancellationToken));
        }

        return results;
    }

    private async Task<CompanyInvoiceAddressCheckResponse> CheckProductionInvoiceAddressAsync(
        Company company,
        CancellationToken cancellationToken)
    {
        var hasCatalogAddress = company.RegistryAddress is not null;
        AsaasCustomerLookupResult lookupResult;
        try
        {
            lookupResult = await asaasCustomerGateway.FindByTaxIdAsync(
                AsaasEnvironment.Production,
                company.TaxId,
                cancellationToken);
        }
        catch (Exception exception) when (
            exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Uma consulta que falha não impede a conferência das demais empresas.
            return new CompanyInvoiceAddressCheckResponse(
                company.TaxId,
                company.DisplayName,
                "Error",
                null,
                [],
                hasCatalogAddress,
                $"Não foi possível consultar o Asaas: {exception.Message}");
        }

        if (lookupResult.Status == AsaasCustomerLookupStatus.NotFound)
        {
            return new CompanyInvoiceAddressCheckResponse(
                company.TaxId,
                company.DisplayName,
                "NotFound",
                null,
                [],
                hasCatalogAddress,
                "Nenhum cliente de produção encontrado para este CNPJ.");
        }

        if (lookupResult.Status == AsaasCustomerLookupStatus.Ambiguous)
        {
            return new CompanyInvoiceAddressCheckResponse(
                company.TaxId,
                company.DisplayName,
                "Ambiguous",
                null,
                [],
                hasCatalogAddress,
                $"Foram encontrados {lookupResult.MatchCount} clientes de produção para o mesmo CNPJ.");
        }

        var customer = lookupResult.Customer
            ?? throw new InvalidOperationException("A consulta do Asaas retornou um resultado inconsistente.");
        var missingFields = customer.MissingInvoiceAddressFields();
        return missingFields.Count == 0
            ? new CompanyInvoiceAddressCheckResponse(
                company.TaxId,
                company.DisplayName,
                "Complete",
                customer.Id,
                [],
                hasCatalogAddress,
                "Endereço completo no Asaas.")
            : new CompanyInvoiceAddressCheckResponse(
                company.TaxId,
                company.DisplayName,
                "Incomplete",
                customer.Id,
                missingFields,
                hasCatalogAddress,
                $"Falta no Asaas: {string.Join(", ", missingFields)}. A nota fiscal seria recusada.");
    }

    public async Task<CompanyAsaasSynchronizationResponse> SynchronizeProductionAsync(
        string taxId,
        string operatorId,
        CancellationToken cancellationToken)
    {
        var company = await RequireCompanyAsync(taxId, cancellationToken);
        var lookupResult = await asaasCustomerGateway.FindByTaxIdAsync(
            AsaasEnvironment.Production,
            company.TaxId,
            cancellationToken);

        if (lookupResult.Status == AsaasCustomerLookupStatus.NotFound)
        {
            await RegisterLookupAuditAsync(
                company,
                operatorId,
                "company.asaas-production-not-found",
                "Nenhum cliente de produção foi encontrado pelo CNPJ. Nenhum dado foi criado no Asaas.",
                cancellationToken);
            return new CompanyAsaasSynchronizationResponse(
                AsaasEnvironment.Production.ToString(),
                "NotFound",
                null,
                null,
                false,
                "Nenhum cliente de produção foi encontrado para este CNPJ.");
        }

        if (lookupResult.Status == AsaasCustomerLookupStatus.Ambiguous)
        {
            await RegisterLookupAuditAsync(
                company,
                operatorId,
                "company.asaas-production-ambiguous",
                $"{lookupResult.MatchCount} clientes de produção foram encontrados para o mesmo CNPJ.",
                cancellationToken);
            return new CompanyAsaasSynchronizationResponse(
                AsaasEnvironment.Production.ToString(),
                "Ambiguous",
                null,
                null,
                false,
                $"Foram encontrados {lookupResult.MatchCount} clientes de produção para o mesmo CNPJ.");
        }

        var customer = lookupResult.Customer
            ?? throw new InvalidOperationException("A consulta do Asaas retornou um resultado inconsistente.");
        await LinkCustomerAsync(
            company,
            AsaasEnvironment.Production,
            customer,
            operatorId,
            createdNow: false,
            cancellationToken);
        return new CompanyAsaasSynchronizationResponse(
            AsaasEnvironment.Production.ToString(),
            "Linked",
            customer.Id,
            customer.Name,
            false,
            "Cliente de produção localizado pelo CNPJ e vinculado. Nenhum dado foi criado no Asaas.");
    }

    private async Task<Company> RequireCompanyAsync(
        string taxId,
        CancellationToken cancellationToken)
    {
        var normalizedTaxId = CompanyTaxId.Normalize(taxId);
        return await companyRepository.FindByTaxIdAsync(normalizedTaxId, cancellationToken)
            ?? throw new NotFoundException(
                $"Empresa {CompanyTaxId.Format(normalizedTaxId)} não encontrada no catálogo.");
    }

    private async Task LinkCustomerAsync(
        Company company,
        AsaasEnvironment asaasEnvironment,
        AsaasCustomer customer,
        string operatorId,
        bool createdNow,
        CancellationToken cancellationToken)
    {
        var linkedAt = DateTimeOffset.UtcNow;
        company.LinkAsaasCustomer(asaasEnvironment, customer.Id, operatorId, linkedAt);
        await companyRepository.UpsertAsync(company, cancellationToken);
        await auditLogRepository.AddAsync(
            AuditLog.Create(
                $"company.asaas-{asaasEnvironment.ToString().ToLowerInvariant()}-linked",
                operatorId,
                linkedAt,
                null,
                null,
                $"Cliente {customer.Id} vinculado automaticamente pelo CNPJ "
                + $"{CompanyTaxId.Format(company.TaxId)}. Criado agora: {createdNow}."),
            cancellationToken);
    }

    private async Task RegisterLookupAuditAsync(
        Company company,
        string operatorId,
        string action,
        string details,
        CancellationToken cancellationToken)
    {
        await auditLogRepository.AddAsync(
            AuditLog.Create(
                action,
                operatorId,
                DateTimeOffset.UtcNow,
                null,
                null,
                $"{CompanyTaxId.Format(company.TaxId)}: {details}"),
            cancellationToken);
    }
}
