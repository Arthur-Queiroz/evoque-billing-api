using Evoque.Billing.Api.Contracts;
using Evoque.Billing.Api.Domain;
using Evoque.Billing.Api.Repositories;

namespace Evoque.Billing.Api.Services;

public sealed class ChargeBatchService(
    IBillingPeriodRepository billingPeriodRepository,
    IBillingDraftRepository billingDraftRepository,
    IChargeBatchRepository chargeBatchRepository,
    IAuditLogRepository auditLogRepository,
    ChargeCreationService chargeCreationService,
    FiscalInvoiceService fiscalInvoiceService,
    TimeProvider timeProvider)
{
    public async Task<ChargeBatchResponse> CreatePreviewAsync(
        CreateChargeBatchPreviewRequest request,
        string operatorId,
        CancellationToken cancellationToken)
    {
        var asaasEnvironment = ParseAsaasEnvironment(request.AsaasEnvironment);
        var billingDraftIds = NormalizeBillingDraftIds(request.BillingDraftIds);
        var chargeBatch = await CreatePreviewForBillingDraftsAsync(
            operatorId,
            request.DueDate,
            asaasEnvironment,
            billingDraftIds,
            null,
            cancellationToken);

        return ChargeBatchResponse.FromDomain(chargeBatch);
    }

    // Mantido temporariamente para clientes que já usam a rota original.
    // Novas telas devem usar prévia, aprovação e execução em etapas separadas.
    public async Task<ChargeBatchResponse> CreateAsync(
        CreateChargeBatchRequest request,
        string operatorId,
        CancellationToken cancellationToken)
    {
        EnsureConfirmationPhrase(request.ConfirmationPhrase);
        var billingDraftIds = NormalizeBillingDraftIds(request.BillingDraftIds);
        var chargeBatch = await CreatePreviewForBillingDraftsAsync(
            operatorId,
            request.DueDate,
            AsaasEnvironment.Sandbox,
            billingDraftIds,
            null,
            cancellationToken);

        await ApproveAsync(chargeBatch.Id, operatorId, cancellationToken);
        return await ExecuteAsync(
            chargeBatch.Id,
            new ExecuteChargeBatchRequest(request.ConfirmationPhrase),
            operatorId,
            cancellationToken);
    }

    public async Task<ChargeBatchResponse> ApproveAsync(
        Guid chargeBatchId,
        string operatorId,
        CancellationToken cancellationToken)
    {
        var chargeBatch = await FindChargeBatchAsync(chargeBatchId, cancellationToken);
        await EnsureBatchContainsNoCancelledDraftsAsync(chargeBatch, cancellationToken);
        var approvedAt = DateTimeOffset.UtcNow;
        chargeBatch.Approve(operatorId, approvedAt);
        await chargeBatchRepository.UpdateAsync(chargeBatch, cancellationToken);
        await auditLogRepository.AddAsync(
            AuditLog.Create(
                "charge-batch.approved",
                operatorId,
                approvedAt,
                chargeBatch.BillingPeriodId,
                null,
                $"Lote {chargeBatch.Id} aprovado para o ambiente {chargeBatch.AsaasEnvironment}."),
            cancellationToken);

        return ChargeBatchResponse.FromDomain(chargeBatch);
    }

    public async Task<ChargeBatchResponse> ExecuteAsync(
        Guid chargeBatchId,
        ExecuteChargeBatchRequest request,
        string operatorId,
        CancellationToken cancellationToken)
    {
        EnsureConfirmationPhrase(request.ConfirmationPhrase);
        var chargeBatch = await FindChargeBatchAsync(chargeBatchId, cancellationToken);
        await EnsureBatchContainsNoCancelledDraftsAsync(chargeBatch, cancellationToken);
        chargeBatch.StartProcessing(DateTimeOffset.UtcNow);
        await chargeBatchRepository.UpdateAsync(chargeBatch, cancellationToken);

        // Depois de "Processing", o lote vai até o fim mesmo que o navegador
        // feche a aba. Parar no meio deixava o lote preso em Processing, sem
        // retry, e com cobranças reais criadas para parte dos itens.
        cancellationToken = CancellationToken.None;
        await auditLogRepository.AddAsync(
            AuditLog.Create(
                "charge-batch.execution-started",
                operatorId,
                chargeBatch.UpdatedAt,
                chargeBatch.BillingPeriodId,
                null,
                $"Execução do lote {chargeBatch.Id} iniciada no ambiente {chargeBatch.AsaasEnvironment}."),
            cancellationToken);

        foreach (var chargeBatchItem in chargeBatch.Items)
        {
            await ExecuteItemAsync(chargeBatch, chargeBatchItem.BillingDraftId, operatorId, cancellationToken);
        }

        chargeBatch.MarkCompleted(DateTimeOffset.UtcNow);
        await chargeBatchRepository.UpdateAsync(chargeBatch, cancellationToken);
        await auditLogRepository.AddAsync(
            AuditLog.Create(
                "charge-batch.completed",
                operatorId,
                chargeBatch.UpdatedAt,
                chargeBatch.BillingPeriodId,
                null,
                $"Lote {chargeBatch.Id} finalizado com status {chargeBatch.Status}."),
            cancellationToken);

        return ChargeBatchResponse.FromDomain(chargeBatch);
    }

    public async Task<ChargeBatchResponse> RetryFailedAsync(
        Guid chargeBatchId,
        RetryFailedChargeBatchRequest request,
        string operatorId,
        CancellationToken cancellationToken)
    {
        EnsureConfirmationPhrase(request.ConfirmationPhrase);
        var originalChargeBatch = await FindChargeBatchAsync(chargeBatchId, cancellationToken);
        var failedBillingDraftIds = originalChargeBatch.Items
            .Where(item => item.Status == ChargeBatchItemStatus.Failed)
            .Select(item => item.BillingDraftId)
            .ToArray();
        if (failedBillingDraftIds.Length == 0)
        {
            throw new ConflictException("Este lote não possui itens com falha para repetir.");
        }

        var retryChargeBatch = await CreatePreviewForBillingDraftsAsync(
            operatorId,
            originalChargeBatch.DueDate,
            originalChargeBatch.AsaasEnvironment,
            failedBillingDraftIds,
            originalChargeBatch.Id,
            cancellationToken);
        retryChargeBatch.Approve(operatorId, DateTimeOffset.UtcNow);
        await chargeBatchRepository.UpdateAsync(retryChargeBatch, cancellationToken);

        return await ExecuteAsync(
            retryChargeBatch.Id,
            new ExecuteChargeBatchRequest(request.ConfirmationPhrase),
            operatorId,
            cancellationToken);
    }

    public async Task<IReadOnlyCollection<ChargeBatchResponse>> ListByBillingPeriodAsync(
        BillingPeriodReference billingPeriodReference,
        CancellationToken cancellationToken)
    {
        var billingPeriod = await billingPeriodRepository.FindByReferenceAsync(
            billingPeriodReference,
            cancellationToken)
            ?? throw new NotFoundException("A competência solicitada não foi encontrada.");

        var chargeBatches = await chargeBatchRepository.ListByBillingPeriodIdAsync(
            billingPeriod.Id,
            cancellationToken);
        return chargeBatches.Select(ChargeBatchResponse.FromDomain).ToArray();
    }

    private async Task<ChargeBatch> CreatePreviewForBillingDraftsAsync(
        string operatorId,
        DateOnly dueDate,
        AsaasEnvironment asaasEnvironment,
        IReadOnlyCollection<Guid> billingDraftIds,
        Guid? retryOfChargeBatchId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(operatorId))
        {
            throw new ValidationException("O responsável pela criação do lote é obrigatório.");
        }

        var currentDate = DateOnly.FromDateTime(timeProvider.GetLocalNow().DateTime);
        if (dueDate < currentDate)
        {
            throw new ValidationException(
                $"O vencimento {dueDate:dd/MM/yyyy} já passou. Selecione uma competência com vencimento a partir de {currentDate:dd/MM/yyyy}.");
        }

        var billingDrafts = new List<BillingDraft>();
        foreach (var billingDraftId in billingDraftIds)
        {
            var billingDraft = await billingDraftRepository.FindByIdAsync(billingDraftId, cancellationToken)
                ?? throw new NotFoundException("Uma das prévias selecionadas não foi encontrada.");
            if (billingDraft.Status != BillingDraftStatus.Approved)
            {
                throw new ConflictException("Todas as prévias do lote precisam estar aprovadas.");
            }

            billingDrafts.Add(billingDraft);
        }

        var billingPeriodIds = billingDrafts.Select(billingDraft => billingDraft.BillingPeriodId).Distinct().ToArray();
        if (billingPeriodIds.Length != 1)
        {
            throw new ValidationException("Todas as prévias de um lote precisam pertencer à mesma competência.");
        }

        // Um retry nasce de um lote concluído com falhas e repete de propósito
        // as prévias que não viraram cobrança; ele não é duplicata.
        if (retryOfChargeBatchId is null)
        {
            await EnsureDraftsAreNotInAnUnresolvedBatchAsync(
                billingPeriodIds[0],
                billingDraftIds,
                cancellationToken);
        }

        var createdAt = DateTimeOffset.UtcNow;
        var chargeBatch = new ChargeBatch(
            billingPeriodIds[0],
            dueDate,
            operatorId,
            asaasEnvironment,
            retryOfChargeBatchId,
            billingDraftIds,
            createdAt);
        await chargeBatchRepository.AddAsync(chargeBatch, cancellationToken);
        await auditLogRepository.AddAsync(
            AuditLog.Create(
                "charge-batch.preview-created",
                operatorId,
                createdAt,
                chargeBatch.BillingPeriodId,
                null,
                $"Prévia do lote {chargeBatch.Id} criada com {billingDraftIds.Count} cobrança(s) para {dueDate:yyyy-MM-dd} no ambiente {asaasEnvironment}."),
            cancellationToken);

        return chargeBatch;
    }

    private async Task ExecuteItemAsync(
        ChargeBatch chargeBatch,
        Guid billingDraftId,
        string operatorId,
        CancellationToken cancellationToken)
    {
        var chargeBatchItem = chargeBatch.GetItem(billingDraftId);
        try
        {
            var chargeCreationResult = await chargeCreationService.CreateAsync(
                billingDraftId,
                chargeBatch.DueDate,
                operatorId,
                ChargeCreationService.RequiredConfirmationPhrase,
                chargeBatch.AsaasEnvironment,
                cancellationToken);
            chargeBatchItem.MarkChargeCreated(
                chargeCreationResult.AsaasPaymentId,
                chargeCreationResult.BankSlipUrl,
                chargeCreationResult.CreatedNow,
                DateTimeOffset.UtcNow);

            // A cobrança já existe no Asaas neste ponto. Uma falha da nota fiscal
            // é registrada em fiscal_invoices e na auditoria pelo próprio serviço;
            // ela nunca pode marcar o item como falho, porque MarkFailed apaga o
            // identificador da cobrança e o boleto real ficaria órfão no lote.
            try
            {
                await fiscalInvoiceService.IssueForChargeAsync(
                    billingDraftId,
                    chargeCreationResult.AsaasPaymentId,
                    operatorId,
                    chargeBatch.AsaasEnvironment,
                    cancellationToken);
            }
            catch (Exception fiscalInvoiceException) when (IsItemFailure(fiscalInvoiceException, cancellationToken))
            {
                await auditLogRepository.AddAsync(
                    AuditLog.Create(
                        "fiscal-invoice.issuance-error",
                        operatorId,
                        DateTimeOffset.UtcNow,
                        chargeBatch.BillingPeriodId,
                        billingDraftId,
                        $"A cobrança foi criada, mas a emissão da nota fiscal falhou: {fiscalInvoiceException.Message}"),
                    cancellationToken);
            }

            await auditLogRepository.AddAsync(
                AuditLog.Create(
                    "charge-batch.item.completed",
                    operatorId,
                    chargeBatchItem.UpdatedAt,
                    chargeBatch.BillingPeriodId,
                    billingDraftId,
                    $"Item da prévia concluído no lote {chargeBatch.Id}."),
                cancellationToken);
        }
        catch (Exception exception) when (IsItemFailure(exception, cancellationToken))
        {
            var failureMessage = GetFailureMessage(exception);
            chargeBatchItem.MarkFailed(failureMessage, DateTimeOffset.UtcNow);
            await auditLogRepository.AddAsync(
                AuditLog.Create(
                    "charge-batch.item.failed",
                    operatorId,
                    chargeBatchItem.UpdatedAt,
                    chargeBatch.BillingPeriodId,
                    billingDraftId,
                    $"Item da prévia falhou no lote {chargeBatch.Id}: {failureMessage}"),
                cancellationToken);
        }

        await chargeBatchRepository.UpdateAsync(chargeBatch, cancellationToken);
    }

    private async Task<ChargeBatch> FindChargeBatchAsync(Guid chargeBatchId, CancellationToken cancellationToken)
    {
        return await chargeBatchRepository.FindByIdAsync(chargeBatchId, cancellationToken)
            ?? throw new NotFoundException("O lote de cobrança não foi encontrado.");
    }

    private async Task EnsureBatchContainsNoCancelledDraftsAsync(
        ChargeBatch chargeBatch,
        CancellationToken cancellationToken)
    {
        foreach (var chargeBatchItem in chargeBatch.Items)
        {
            var billingDraft = await billingDraftRepository.FindByIdAsync(
                chargeBatchItem.BillingDraftId,
                cancellationToken)
                ?? throw new NotFoundException("Uma das prévias do lote não foi encontrada.");
            if (billingDraft.Status == BillingDraftStatus.Cancelled)
            {
                throw new ConflictException(
                    "Este lote contém uma prévia cancelada e não pode ser aprovado ou executado.");
            }
        }
    }

    private static Guid[] NormalizeBillingDraftIds(IReadOnlyCollection<Guid> requestedBillingDraftIds)
    {
        var billingDraftIds = requestedBillingDraftIds
            .Where(billingDraftId => billingDraftId != Guid.Empty)
            .Distinct()
            .ToArray();
        if (billingDraftIds.Length == 0)
        {
            throw new ValidationException("Selecione ao menos uma prévia para criar o lote.");
        }

        return billingDraftIds;
    }

    private static AsaasEnvironment ParseAsaasEnvironment(string requestedAsaasEnvironment)
    {
        if (Enum.TryParse<AsaasEnvironment>(requestedAsaasEnvironment, true, out var asaasEnvironment))
        {
            return asaasEnvironment;
        }

        throw new ValidationException("Selecione o ambiente Asaas Sandbox ou Production.");
    }

    private static void EnsureConfirmationPhrase(string confirmationPhrase)
    {
        if (!string.Equals(
                confirmationPhrase?.Trim(),
                ChargeCreationService.RequiredConfirmationPhrase,
                StringComparison.Ordinal))
        {
            throw new ValidationException("Digite CONFIRMAR para autorizar a criação do lote.");
        }
    }

    /// <summary>
    /// Impede uma segunda prévia para uma empresa que já está em um lote não
    /// concluído. Sem isso, repetir "Gerar prévia do ciclo" acumulava lotes
    /// idênticos e cada um deles emitiria uma cobrança para a mesma prévia — no
    /// Sandbox a idempotência não protege, então sairiam boletos duplicados.
    /// </summary>
    private async Task EnsureDraftsAreNotInAnUnresolvedBatchAsync(
        Guid billingPeriodId,
        IReadOnlyCollection<Guid> billingDraftIds,
        CancellationToken cancellationToken)
    {
        var existingChargeBatches = await chargeBatchRepository.ListByBillingPeriodIdAsync(
            billingPeriodId,
            cancellationToken);
        var unresolvedChargeBatch = existingChargeBatches.FirstOrDefault(chargeBatch =>
            IsUnresolved(chargeBatch.Status)
            && chargeBatch.Items.Any(item => billingDraftIds.Contains(item.BillingDraftId)));
        if (unresolvedChargeBatch is null)
        {
            return;
        }

        throw new ConflictException(
            $"O lote {unresolvedChargeBatch.Id} já contém uma das prévias selecionadas e ainda não foi "
            + "concluído. Aprove ou execute esse lote em vez de criar outro.");
    }

    private static bool IsUnresolved(ChargeBatchStatus status)
    {
        return status is ChargeBatchStatus.AwaitingApproval
            or ChargeBatchStatus.Approved
            or ChargeBatchStatus.Processing;
    }

    /// <summary>
    /// Um cancelamento só interrompe o lote quando foi pedido. O timeout do
    /// HttpClient também chega como OperationCanceledException; tratá-lo como
    /// cancelamento deixava o lote preso em Processing.
    /// </summary>
    private static bool IsItemFailure(Exception exception, CancellationToken cancellationToken)
    {
        return exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested;
    }

    private static string GetFailureMessage(Exception exception)
    {
        return exception switch
        {
            DomainException => exception.Message,
            OperationCanceledException or HttpRequestException =>
                "O Asaas não respondeu a tempo. A cobrança pode ter sido criada; "
                + "repetir o item verifica antes de emitir outra.",
            _ => "Não foi possível concluir a cobrança. Tente novamente ou consulte o suporte técnico.",
        };
    }
}
