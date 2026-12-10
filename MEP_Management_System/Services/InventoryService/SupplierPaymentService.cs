using System.Security.Claims;
using MEP_Management_System.DTOs.InventoryDTOs;
using MEP_Management_System.Exceptions;
using MEP_Management_System.Models;
using MEP_Management_System.Services;
using Microsoft.EntityFrameworkCore;

namespace MEP_Management_System.Services.InventoryService;

public class SupplierPaymentService : ISupplierPaymentService
{
    private readonly MEPDatabaseContext _context;
    private readonly ICurrentBranchAccessor _currentBranch;
    private readonly ISupplierDebtService _debtService;

    public SupplierPaymentService(MEPDatabaseContext context, ICurrentBranchAccessor currentBranch, ISupplierDebtService debtService)
    {
        _context = context;
        _currentBranch = currentBranch;
        _debtService = debtService;
    }

    private static bool IsOwner(ClaimsPrincipal user) => user?.IsInRole("Owner") ?? false;

    // shortcut: chi nhanh cua phieu chi suy qua NCC; phieu khong con gan NCC (hi tai khong co loi nao tao ra) thi bo qua check.
    private async Task EnsureSameBranchAsync(Guid supplierId, ClaimsPrincipal user)
    {
        if (IsOwner(user)) return;
        var branchId = _currentBranch.GetBranchId();
        var supplier = await _context.Suppliers.AsNoTracking().FirstOrDefaultAsync(s => s.SupplierId == supplierId);
        if (supplier == null)
            throw new BusinessException("Khong tim thay nha cung cap.");
        if (branchId == null || supplier.BranchId != branchId.Value)
            throw new BusinessException("Ban khong co quyen thanh toan cho NCC cua chi nhanh khac.");
    }

    public async Task<(List<SupplierPaymentResponseDto> Items, int TotalCount)> GetPaymentsAsync(
        Guid? branchId, Guid? supplierId, int pageNumber, int pageSize)
    {
        var query = _context.SupplierPayments
            .Include(p => p.Supplier)
            .Include(p => p.PurchaseOrder)
            .Include(p => p.RecordedByUser)
            .AsQueryable();

        if (branchId.HasValue)
        {
            query = query.Where(p => p.Supplier != null && p.Supplier.BranchId == branchId.Value);
        }

        if (supplierId.HasValue)
            query = query.Where(p => p.SupplierId == supplierId.Value);

        var totalCount = await query.CountAsync();

        var items = await query
            .OrderByDescending(p => p.CreatedAt)
            .Skip((pageNumber - 1) * pageSize)
            .Take(pageSize)
            .Select(p => new SupplierPaymentResponseDto
            {
                PaymentId = p.PaymentId,
                SupplierId = p.SupplierId,
                SupplierName = p.Supplier != null ? p.Supplier.SupplierName : "",
                OrderCode = p.PurchaseOrder != null ? p.PurchaseOrder.OrderCode : null,
                Amount = p.Amount,
                PaymentDate = p.PaymentDate.ToString("yyyy-MM-dd HH:mm"),
                PaymentMethod = p.PaymentMethod,
                ReferenceCode = p.ReferenceCode,
                Note = p.Note,
                RecordedByName = p.RecordedByUser != null ? p.RecordedByUser.Username : "",
                Status = p.IsDeleted == 1 ? "CANCELLED" : "ACTIVE",
                CreatedBy = p.CreatedBy
            }).ToListAsync();

        return (items, totalCount);
    }

    public async Task<Guid> CreatePaymentAsync(CreateSupplierPaymentDto dto, Guid currentUserId, ClaimsPrincipal user)
    {
        await EnsureSameBranchAsync(dto.SupplierId, user);

        // BE kiem tra du no (FE chan duoc thi qua API goi truc tiep duoc).
        var debt = await _debtService.CalculateCurrentDebtAsync(dto.SupplierId);
        if (dto.Amount > debt.CurrentDebt)
            throw new BusinessException($"So tien vuot du no hien tai ({debt.CurrentDebt:N0} VNĐ) cua NCC nay.");

        var payment = new SupplierPayment
        {
            PaymentId = Guid.NewGuid(),
            SupplierId = dto.SupplierId,
            PurchaseOrderId = dto.PurchaseOrderId,
            Amount = dto.Amount,
            PaymentDate = DateTime.UtcNow,
            PaymentMethod = dto.PaymentMethod,
            ReferenceCode = dto.ReferenceCode,
            Note = dto.Note,
            RecordedBy = currentUserId,
            CreatedAt = DateTime.UtcNow,
            IsDeleted = 0,
            CreatedBy = null
        };

        _context.SupplierPayments.Add(payment);
        await _context.SaveChangesAsync();

        return payment.PaymentId;
    }

    public async Task<bool> UpdatePaymentAsync(Guid id, UpdateSupplierPaymentDto dto, ClaimsPrincipal user)
    {
        var payment = await _context.SupplierPayments.FindAsync(id);
        if (payment == null)
            throw new KeyNotFoundException($"No payment with ID: {id}");
        await EnsureSameBranchAsync(payment.SupplierId, user);

        if (dto.Amount.HasValue && dto.Amount.Value > 0) payment.Amount = dto.Amount.Value;
        if (!string.IsNullOrWhiteSpace(dto.PaymentMethod)) payment.PaymentMethod = dto.PaymentMethod;
        if (dto.ReferenceCode != null) payment.ReferenceCode = dto.ReferenceCode;
        if (dto.Note != null) payment.Note = dto.Note;

        await _context.SaveChangesAsync();
        return true;
    }

    public async Task<bool> DeletePaymentAsync(Guid id, ClaimsPrincipal user)
    {
        var payment = await _context.SupplierPayments.FindAsync(id);
        if (payment == null)
            throw new KeyNotFoundException($"No payment with ID: {id}");
        await EnsureSameBranchAsync(payment.SupplierId, user);

        payment.IsDeleted = 1;
        await _context.SaveChangesAsync();
        return true;
    }
}
