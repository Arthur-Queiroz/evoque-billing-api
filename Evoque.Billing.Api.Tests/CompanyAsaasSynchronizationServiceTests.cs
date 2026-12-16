using Evoque.Billing.Api.Contracts;
using Evoque.Billing.Api.Domain;
using Evoque.Billing.Api.Integrations.Asaas;
using Evoque.Billing.Api.Repositories;
using Evoque.Billing.Api.Services;

namespace Evoque.Billing.Api.Tests;

public sealed class CompanyAsaasSynchronizationServiceTests
{
    private const string CompanyTaxId = "56087276000103";
    private const string OperatorId = "operador@evoque";

    [Fact]
    public async Task SynchronizeSandboxAsync_CreatesAndPersistsATestCustomerWhenMissing()
    {
        var scenario = CreateScenario(AsaasCustomerLookupResult.NotFound());

        var response = await scenario.Service.SynchronizeSandboxAsync(
            CompanyTaxId,
            new SynchronizeCompanyAsaasSandboxRequest("teste@evoque.com.br"),
            OperatorId,
            CancellationToken.None);

        Assert.True(response.CreatedNow);
        Assert.Equal("Linked", response.Status);
        Assert.Equal("cus_sandbox_created", response.CustomerId);
        Assert.Equal(1, scenario.Gateway.CreateSandboxCallCount);
        Assert.Equal(
            "cus_sandbox_created",
            scenario.DataStore.Companies[CompanyTaxId].AsaasSandboxCustomerId);
        Assert.Null(scenario.DataStore.Companies[CompanyTaxId].AsaasProductionCustomerId);
    }

    [Fact]
    public async Task SynchronizeSandboxAsync_ReusesTheCustomerFoundByTaxId()
    {
        var existingCustomer = new AsaasCustomer(
            "cus_sandbox_existing",
            "Open Sports",
            CompanyTaxId,
            "teste@evoque.com.br",
            null);
        var scenario = CreateScenario(AsaasCustomerLookupResult.Found(existingCustomer));

        var response = await scenario.Service.SynchronizeSandboxAsync(
            CompanyTaxId,
            new SynchronizeCompanyAsaasSandboxRequest("teste@evoque.com.br"),
            OperatorId,
            CancellationToken.None);

        Assert.False(response.CreatedNow);
        Assert.Equal("cus_sandbox_existing", response.CustomerId);
        Assert.Equal(0, scenario.Gateway.CreateSandboxCallCount);
        Assert.Equal(
            "cus_sandbox_existing",
            scenario.DataStore.Companies[CompanyTaxId].AsaasSandboxCustomerId);
    }

    [Fact]
    public async Task SynchronizeProductionAsync_LinksTheExistingCustomerWithoutCreatingAnything()
    {
        var productionCustomer = new AsaasCustomer(
            "cus_production",
            "Open Sports",
            CompanyTaxId,
            "financeiro@empresa.com.br",
            null);
        var scenario = CreateScenario(AsaasCustomerLookupResult.Found(productionCustomer));

        var response = await scenario.Service.SynchronizeProductionAsync(
            CompanyTaxId,
            OperatorId,
            CancellationToken.None);

        Assert.Equal("Linked", response.Status);
        Assert.False(response.CreatedNow);
        Assert.Equal(0, scenario.Gateway.CreateSandboxCallCount);
        Assert.Equal(
            "cus_production",
            scenario.DataStore.Companies[CompanyTaxId].AsaasProductionCustomerId);
    }

    [Theory]
    [InlineData(AsaasCustomerLookupStatus.NotFound, "NotFound")]
    [InlineData(AsaasCustomerLookupStatus.Ambiguous, "Ambiguous")]
    public async Task SynchronizeProductionAsync_DoesNotCreateOrLinkWhenLookupIsNotUnique(
        AsaasCustomerLookupStatus lookupStatus,
        string expectedStatus)
    {
        var lookupResult = lookupStatus == AsaasCustomerLookupStatus.NotFound
            ? AsaasCustomerLookupResult.NotFound()
            : AsaasCustomerLookupResult.Ambiguous(2);
        var scenario = CreateScenario(lookupResult);

        var response = await scenario.Service.SynchronizeProductionAsync(
            CompanyTaxId,
            OperatorId,
            CancellationToken.None);

        Assert.Equal(expectedStatus, response.Status);
        Assert.Equal(0, scenario.Gateway.CreateSandboxCallCount);
        Assert.Null(scenario.DataStore.Companies[CompanyTaxId].AsaasProductionCustomerId);
    }

    /// <summary>
    /// O Asaas recusa a nota fiscal quando o tomador não tem endereço completo.
    /// O catálogo já recebe esse endereço da BrasilAPI, então o espelho de teste
    /// nasce com ele — é o que torna a simulação fiel ao que produção fará.
    /// </summary>
    [Fact]
    public async Task SynchronizeSandboxAsync_SendsTheCatalogAddressWhenCreatingTheMirror()
    {
        var scenario = CreateScenario(AsaasCustomerLookupResult.NotFound());
        var company = scenario.DataStore.Companies[CompanyTaxId];
        company.ApplyRegistryData(
            "OPEN SPORTS LTDA",
            "Open Sports",
            "ATIVA",
            new CompanyRegistryAddress(
                "Rua Silva Jardim",
                "270",
                "Sala 4",
                "Centro",
                "Santo André",
                "SP",
                "09190370"),
            DateTimeOffset.UtcNow);

        await scenario.Service.SynchronizeSandboxAsync(
            CompanyTaxId,
            new SynchronizeCompanyAsaasSandboxRequest("teste@evoque.com.br"),
            OperatorId,
            CancellationToken.None);

        Assert.Equal(1, scenario.Gateway.CreateSandboxCallCount);
        var endereco = scenario.Gateway.LastSandboxAddress;
        Assert.NotNull(endereco);
        Assert.Equal("Rua Silva Jardim", endereco.Street);
        Assert.Equal("270", endereco.Number);
        Assert.Equal("Centro", endereco.Neighborhood);
        Assert.Equal("09190370", endereco.PostalCode);
    }

    /// <summary>
    /// Uma empresa sem endereço no catálogo continua tendo o espelho criado. A
    /// nota dela falhará com a mensagem do Asaas, que a tela exibe — é melhor
    /// expor a lacuna do que escondê-la com um endereço inventado.
    /// </summary>
    [Fact]
    public async Task SynchronizeSandboxAsync_StillCreatesTheMirrorWithoutACatalogAddress()
    {
        var scenario = CreateScenario(AsaasCustomerLookupResult.NotFound());

        var resultado = await scenario.Service.SynchronizeSandboxAsync(
            CompanyTaxId,
            new SynchronizeCompanyAsaasSandboxRequest("teste@evoque.com.br"),
            OperatorId,
            CancellationToken.None);

        Assert.Equal(1, scenario.Gateway.CreateSandboxCallCount);
        Assert.Null(scenario.Gateway.LastSandboxAddress);
        Assert.Equal("Linked", resultado.Status);
    }

    /// <summary>
    /// Pendência 2.3: espelhos criados antes de o endereço ir na criação ficaram
    /// sem ele. Ao sincronizar de novo, o endereço do catálogo é completado.
    /// </summary>
    [Fact]
    public async Task SynchronizeSandboxAsync_FillsTheCatalogAddressOnAnExistingMirrorWithoutIt()
    {
        var existingCustomer = new AsaasCustomer(
            "cus_sandbox_existing",
            "Open Sports",
            CompanyTaxId,
            "teste@evoque.com.br",
            null);
        var scenario = CreateScenario(AsaasCustomerLookupResult.Found(existingCustomer));
        ApplyCatalogAddress(scenario.DataStore.Companies[CompanyTaxId]);

        var response = await scenario.Service.SynchronizeSandboxAsync(
            CompanyTaxId,
            new SynchronizeCompanyAsaasSandboxRequest("teste@evoque.com.br"),
            OperatorId,
            CancellationToken.None);

        Assert.Equal(0, scenario.Gateway.CreateSandboxCallCount);
        var update = Assert.Single(scenario.Gateway.AddressUpdates);
        Assert.Equal("cus_sandbox_existing", update.CustomerId);
        Assert.Equal("Rua Silva Jardim", update.Address.Street);
        Assert.Equal("09190370", update.Address.PostalCode);
        Assert.Contains("endereço", response.Message, StringComparison.Ordinal);
        Assert.Equal("cus_sandbox_existing", scenario.DataStore.Companies[CompanyTaxId].AsaasSandboxCustomerId);
    }

    [Fact]
    public async Task SynchronizeSandboxAsync_DoesNotTouchAMirrorThatAlreadyHasAnAddress()
    {
        var existingCustomer = new AsaasCustomer(
            "cus_sandbox_existing",
            "Open Sports",
            CompanyTaxId,
            "teste@evoque.com.br",
            null,
            "Rua A",
            "10",
            "Centro",
            "09190-370");
        var scenario = CreateScenario(AsaasCustomerLookupResult.Found(existingCustomer));
        ApplyCatalogAddress(scenario.DataStore.Companies[CompanyTaxId]);

        await scenario.Service.SynchronizeSandboxAsync(
            CompanyTaxId,
            new SynchronizeCompanyAsaasSandboxRequest("teste@evoque.com.br"),
            OperatorId,
            CancellationToken.None);

        Assert.Empty(scenario.Gateway.AddressUpdates);
    }

    [Fact]
    public async Task SynchronizeSandboxAsync_DoesNotUpdateTheMirrorWithoutACatalogAddress()
    {
        var existingCustomer = new AsaasCustomer(
            "cus_sandbox_existing",
            "Open Sports",
            CompanyTaxId,
            "teste@evoque.com.br",
            null);
        var scenario = CreateScenario(AsaasCustomerLookupResult.Found(existingCustomer));

        await scenario.Service.SynchronizeSandboxAsync(
            CompanyTaxId,
            new SynchronizeCompanyAsaasSandboxRequest("teste@evoque.com.br"),
            OperatorId,
            CancellationToken.None);

        Assert.Empty(scenario.Gateway.AddressUpdates);
    }

    /// <summary>
    /// Pendência 2.4: a conferência lista, por empresa ativa, se o cliente de
    /// Produção tem o endereço que a NFS-e exige, sem criar nem alterar nada no
    /// Asaas. Uma consulta que falha não interrompe as demais.
    /// </summary>
    [Fact]
    public async Task CheckProductionInvoiceAddressesAsync_ReportsEachActiveCompanyWithoutChangingAsaas()
    {
        const string completeTaxId = "11111111000191";
        const string incompleteTaxId = "22222222000191";
        const string notFoundTaxId = "33333333000191";
        const string failingTaxId = "44444444000191";
        const string inactiveTaxId = "55555555000191";
        var scenario = CreateScenario(AsaasCustomerLookupResult.NotFound());
        scenario.DataStore.Companies.Clear();
        AddCompany(scenario.DataStore, completeTaxId, "Alfa");
        AddCompany(scenario.DataStore, incompleteTaxId, "Beta");
        AddCompany(scenario.DataStore, notFoundTaxId, "Gama");
        AddCompany(scenario.DataStore, failingTaxId, "Delta");
        var inactiveCompany = AddCompany(scenario.DataStore, inactiveTaxId, "Inativa");
        inactiveCompany.Deactivate(OperatorId, DateTimeOffset.UtcNow);
        scenario.Gateway.LookupsByTaxId[completeTaxId] = () => AsaasCustomerLookupResult.Found(
            new AsaasCustomer("cus_alfa", "Alfa", completeTaxId, null, null, "Rua A", "1", "Centro", "09190370"));
        scenario.Gateway.LookupsByTaxId[incompleteTaxId] = () => AsaasCustomerLookupResult.Found(
            new AsaasCustomer("cus_beta", "Beta", incompleteTaxId, null, null, "Rua B", null, "", "0919"));
        scenario.Gateway.LookupsByTaxId[failingTaxId] =
            () => throw new HttpRequestException("Asaas indisponível.");

        var results = (await scenario.Service.CheckProductionInvoiceAddressesAsync(CancellationToken.None))
            .ToDictionary(result => result.TaxId);

        Assert.Equal(4, results.Count);
        Assert.DoesNotContain(inactiveTaxId, results.Keys);
        Assert.Equal("Complete", results[completeTaxId].Status);
        Assert.Equal("Incomplete", results[incompleteTaxId].Status);
        Assert.Equal(["número", "bairro", "CEP"], results[incompleteTaxId].MissingFields);
        Assert.Equal("cus_beta", results[incompleteTaxId].CustomerId);
        Assert.Equal("NotFound", results[notFoundTaxId].Status);
        Assert.Equal("Error", results[failingTaxId].Status);
        Assert.Contains("Asaas indisponível.", results[failingTaxId].Message, StringComparison.Ordinal);
        Assert.All(scenario.Gateway.LookupEnvironments, environment => Assert.Equal(AsaasEnvironment.Production, environment));
        Assert.Equal(0, scenario.Gateway.CreateSandboxCallCount);
        Assert.Empty(scenario.Gateway.AddressUpdates);
        Assert.All(scenario.DataStore.Companies.Values, company => Assert.Null(company.AsaasProductionCustomerId));
    }

    [Theory]
    [InlineData("Rua A", "1", "Centro", "09190-370", "")]
    [InlineData(null, "1", "Centro", "09190370", "logradouro")]
    [InlineData("Rua A", " ", "Centro", "09190370", "número")]
    [InlineData("Rua A", "1", null, "09190370", "bairro")]
    [InlineData("Rua A", "1", "Centro", "0919037", "CEP")]
    [InlineData(null, null, null, null, "logradouro,número,bairro,CEP")]
    public void MissingInvoiceAddressFields_ListsWhatTheInvoiceRequires(
        string? address,
        string? addressNumber,
        string? province,
        string? postalCode,
        string expectedMissingFields)
    {
        var customer = new AsaasCustomer("cus", "Empresa", CompanyTaxId, null, null, address, addressNumber, province, postalCode);

        Assert.Equal(expectedMissingFields, string.Join(",", customer.MissingInvoiceAddressFields()));
    }

    private static void ApplyCatalogAddress(Company company)
    {
        company.ApplyRegistryData(
            "OPEN SPORTS LTDA",
            "Open Sports",
            "ATIVA",
            new CompanyRegistryAddress(
                "Rua Silva Jardim",
                "270",
                "Sala 4",
                "Centro",
                "Santo André",
                "SP",
                "09190370"),
            DateTimeOffset.UtcNow);
    }

    private static Company AddCompany(InMemoryBillingDataStore dataStore, string taxId, string name)
    {
        var company = Company.CreateManually(taxId, name, OperatorId, DateTimeOffset.UtcNow);
        dataStore.Companies[taxId] = company;
        return company;
    }

    private static TestScenario CreateScenario(AsaasCustomerLookupResult lookupResult)
    {
        var dataStore = new InMemoryBillingDataStore();
        var companyRepository = new InMemoryCompanyRepository(dataStore);
        var company = Company.CreateManually(
            CompanyTaxId,
            "Open Sports",
            OperatorId,
            DateTimeOffset.UtcNow);
        dataStore.Companies[CompanyTaxId] = company;
        var gateway = new StubAsaasCustomerGateway(lookupResult);
        return new TestScenario(
            new CompanyAsaasSynchronizationService(
                companyRepository,
                gateway,
                new InMemoryAuditLogRepository(dataStore)),
            gateway,
            dataStore);
    }

    private sealed record TestScenario(
        CompanyAsaasSynchronizationService Service,
        StubAsaasCustomerGateway Gateway,
        InMemoryBillingDataStore DataStore);

    private sealed class StubAsaasCustomerGateway(AsaasCustomerLookupResult lookupResult)
        : IAsaasCustomerGateway
    {
        public int CreateSandboxCallCount { get; private set; }

        public CompanyRegistryAddress? LastSandboxAddress { get; private set; }

        public Dictionary<string, Func<AsaasCustomerLookupResult>> LookupsByTaxId { get; } = [];

        public List<AsaasEnvironment> LookupEnvironments { get; } = [];

        public List<(string CustomerId, CompanyRegistryAddress Address)> AddressUpdates { get; } = [];

        public Task<AsaasCustomerPage> ListAsync(
            string? searchTerm,
            int offset,
            int limit,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(new AsaasCustomerPage([], false, 0));
        }

        public Task<AsaasCustomerLookupResult> FindByTaxIdAsync(
            AsaasEnvironment asaasEnvironment,
            string taxId,
            CancellationToken cancellationToken)
        {
            LookupEnvironments.Add(asaasEnvironment);
            return Task.FromResult(
                LookupsByTaxId.TryGetValue(taxId, out var lookup) ? lookup() : lookupResult);
        }

        public Task UpdateSandboxAddressAsync(
            string customerId,
            CompanyRegistryAddress registryAddress,
            CancellationToken cancellationToken)
        {
            AddressUpdates.Add((customerId, registryAddress));
            return Task.CompletedTask;
        }

        public Task<AsaasCustomer> CreateSandboxAsync(
            string name,
            string taxId,
            string email,
            CompanyRegistryAddress? registryAddress,
            CancellationToken cancellationToken)
        {
            CreateSandboxCallCount++;
            LastSandboxAddress = registryAddress;
            return Task.FromResult(
                new AsaasCustomer(
                    "cus_sandbox_created",
                    name,
                    taxId,
                    email,
                    null));
        }
    }
}
