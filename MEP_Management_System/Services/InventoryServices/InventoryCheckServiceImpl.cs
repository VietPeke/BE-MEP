using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using MEP_Management_System.DTOs;
using MEP_Management_System.DTOs.InventoryDTOs;
using MEP_Management_System.Exceptions;
using MEP_Management_System.Hubs;
using MEP_Management_System.Models;
using CancelTicketDto = MEP_Management_System.DTOs.InventoryDTOs.CancelInventoryCheckDto;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace MEP_Management_System.Services.InventoryServices;

public class InventoryCheckServiceImpl : IInventoryCheckService
{
    private readonly MEPDatabaseContext _context;
    private readonly ICurrentBranchAccessor _currentBranch;
    private readonly IHubContext<InventoryHub> _hub;

    public InventoryCheckServiceImpl(
        MEPDatabaseContext context,
        ICurrentBranchAccessor currentBranch,
        IHubContext<InventoryHub> hub)
    {
        _context = context;
        _currentBranch = currentBranch;
        _hub = hub;
    }

    private Guid? GetCurrentUserId(ClaimsPrincipal user)
    {
        var userIdClaim = user.FindFirst("userId")?.Value ?? user.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        return Guid.TryParse(userIdClaim, out Guid userId) ? userId : null;
    }

    private bool IsOwner(ClaimsPrincipal user) => user.IsInRole("Owner");

    private static DateTime UtcNow() => DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Unspecified);

    public async Task<ApiResponse<PaginatedResponse<InventoryCheckResponseDto>>> GetInventoryChecksAsync(
        ClaimsPrincipal user, Guid? branchId, string? status, DateTime? fromDate, DateTime? toDate,
        int pageNumber, int pageSize)
    {
        var list = _context.StockTickets
            .AsNoTracking()
            .Include(st => st.User)
            .Include(st => st.AssigneeUser)
            .Include(st => st.StockTicketItems)
            .Where(st => st.TicketType == "INVENTORY_CHECK");

        if (!IsOwner(user))
        {
            if (!branchId.HasValue)
                throw new UnauthorizedAccessException("JWT token is missing or invalid");
            list = list.Where(st => st.BranchId == branchId.Value);
        }

        if (!string.IsNullOrWhiteSpace(status))
            list = list.Where(st => st.Status == status);

        if (fromDate.HasValue)
        {
            var localFrom = DateTime.SpecifyKind(fromDate.Value.Date, DateTimeKind.Unspecified);
            var utcFrom = TimeZoneInfo.ConvertTimeToUtc(localFrom, VietnamTime.Tz);
            list = list.Where(st => st.CreatedAt >= utcFrom);
        }

        if (toDate.HasValue)
        {
            var localTo = DateTime.SpecifyKind(toDate.Value.Date.AddDays(1), DateTimeKind.Unspecified);
            var utcTo = TimeZoneInfo.ConvertTimeToUtc(localTo, VietnamTime.Tz);
            list = list.Where(st => st.CreatedAt < utcTo);
        }

        list = list.OrderByDescending(st => st.CreatedAt);
        var totalCount = await list.CountAsync();
        var totalPages = (int)Math.Ceiling(totalCount / (double)pageSize);

        var items = await list.Skip((pageNumber - 1) * pageSize).Take(pageSize).ToListAsync();

        return new ApiResponse<PaginatedResponse<InventoryCheckResponseDto>>
        {
            Success = true,
            Message = "Inventory checks retrieved successfully",
            Data = new PaginatedResponse<InventoryCheckResponseDto>
            {
                Items = items.Select(MapToInventoryCheckResponse).ToList(),
                TotalCount = totalCount,
                PageNumber = pageNumber,
                PageSize = pageSize,
                TotalPages = totalPages,
                HasNextPage = pageNumber < totalPages,
                HasPreviousPage = pageNumber > 1
            }
        };
    }

    public async Task<ApiResponse<InventoryCheckResponseDto>> GetInventoryCheckByIdAsync(ClaimsPrincipal user, Guid id, Guid? branchId)
    {
        var stockTicketQuery = _context.StockTickets
            .AsNoTracking()
            .Include(st => st.User)
            .Include(st => st.AssigneeUser)
            .Include(st => st.StockTicketItems).ThenInclude(item => item.BranchProduct).ThenInclude(bp => bp.Product)
            .Where(st => st.StockTicketId == id && st.TicketType == "INVENTORY_CHECK");

        if (!IsOwner(user))
        {
            if (branchId == null)
                throw new UnauthorizedAccessException("JWT token is missing or invalid");
            stockTicketQuery = stockTicketQuery.Where(st => st.BranchId == branchId.Value);
        }

        var stockTicket = await stockTicketQuery.FirstOrDefaultAsync();

        if (stockTicket == null)
            throw new KeyNotFoundException($"Khong tim thay phieu kiem ke voi ID: {id}");

        return new ApiResponse<InventoryCheckResponseDto>
        {
            Success = true,
            Message = "Inventory check retrieved successfully",
            Data = MapToInventoryCheckResponse(stockTicket)
        };
    }

    public async Task<ApiResponse<object>> CreateInventoryCheckAsync(ClaimsPrincipal user, InventoryCheckCreateDto dto, Guid? branchIdOverride)
    {
        var currentUserId = GetCurrentUserId(user);
        if (currentUserId == null)
            throw new UnauthorizedAccessException("Khong xac dinh duoc nguoi dung tu Token.");

        var userEntity = await _context.Users.AsNoTracking().FirstOrDefaultAsync(u => u.UserId == currentUserId.Value);
        Guid? resolvedBranchId = null;

        if (userEntity?.DefaultBranchId != null && userEntity.DefaultBranchId != Guid.Empty)
            resolvedBranchId = userEntity.DefaultBranchId;
        else if (branchIdOverride.HasValue)
            resolvedBranchId = branchIdOverride.Value;
        else if (_currentBranch.GetBranchId().HasValue)
            resolvedBranchId = _currentBranch.GetBranchId();
        else
        {
            var activeBranch = await _context.Branches.AsNoTracking().Where(b => b.IsActive == 1).FirstOrDefaultAsync();
            resolvedBranchId = activeBranch?.BranchId;
        }

        if (resolvedBranchId == null)
            throw new BusinessException("Khong tim thay chi nhanh hop le.");

        if (dto.Items == null || dto.Items.Count == 0)
            throw new BusinessException("Validation failed", "Phai co it nhat 1 san pham.");

        var currentTime = UtcNow();
        var ticketCode = $"CHK-{currentTime:yyyyMMddHHmmss}";

        using var transaction = await _context.Database.BeginTransactionAsync();
        try
        {
            var stockTicket = new StockTicket
            {
                StockTicketId = Guid.NewGuid(),
                TicketCode = ticketCode,
                BranchId = resolvedBranchId.Value,
                UserId = currentUserId.Value,
                TicketType = "INVENTORY_CHECK",
                // FE chi cho nhap so luong khi trang thai DRAFT; fill-actual se chuyen sang PENDING (cho duyet).
                Status = "DRAFT",
                Notes = dto.Note ?? dto.Reason,
                Reason = dto.Reason,
                AssigneeUserId = dto.AssigneeUserId,
                CreatedAt = currentTime
            };

            _context.StockTickets.Add(stockTicket);

            foreach (var item in dto.Items)
            {
                Guid parsedId;
                bool isGuid = Guid.TryParse(item.Id, out parsedId);

                var branchProduct = await _context.BranchProducts
                    .Include(bp => bp.Product)
                    .FirstOrDefaultAsync(bp =>
                        ((isGuid && (bp.BranchProductId == parsedId || bp.ProductId == parsedId))
                        || (!isGuid && bp.Product != null && bp.Product.ProductCode == item.Id))
                        && bp.BranchId == resolvedBranchId.Value);

                if (branchProduct == null)
                    throw new KeyNotFoundException($"Product/BranchProduct with ID/Code '{item.Id}' was not found.");

                var ticketItem = new StockTicketItem
                {
                    TicketItemId = Guid.NewGuid(),
                    StockTicketId = stockTicket.StockTicketId,
                    BranchProductId = branchProduct.BranchProductId,
                    SystemQuantity = branchProduct.ActualStock,
                    ActualQuantity = 0m,
                    Discrepancy = 0m,
                    UnitPrice = branchProduct.CostPrice,
                    UnitName = branchProduct.Product?.BaseUnit ?? "",
                    WarrantyPeriod = branchProduct.Product?.WarrantyPeriod ?? 0,
                    WarrantyUnit = branchProduct.Product?.WarrantyUnit ?? "MONTH"
                };

                _context.StockTicketItems.Add(ticketItem);
            }

            await _context.SaveChangesAsync();
            await transaction.CommitAsync();

            return new ApiResponse<object>
            {
                Success = true,
                Message = "Inventory check created successfully.",
                Data = new { TicketId = stockTicket.StockTicketId, TicketCode = stockTicket.TicketCode, BranchId = stockTicket.BranchId, Status = stockTicket.Status }
            };
        }
        catch
        {
            await transaction.RollbackAsync();
            throw;
        }
    }

    public async Task<ApiResponse<InventoryCheckResponseDto>> UpdateInventoryCheckAsync(ClaimsPrincipal user, Guid id, InventoryCheckUpdateDto dto, Guid? branchId)
    {
        var currentUserId = GetCurrentUserId(user);
        var stockTicketQuery = _context.StockTickets
            .Include(st => st.StockTicketItems)
            .Include(st => st.AssigneeUser)
            .Where(st => st.StockTicketId == id && st.TicketType == "INVENTORY_CHECK");

        if (!IsOwner(user))
        {
            if (branchId == null)
                throw new UnauthorizedAccessException("JWT token is missing or invalid");
            stockTicketQuery = stockTicketQuery.Where(st => st.BranchId == branchId.Value);
        }

        var stockTicket = await stockTicketQuery.FirstOrDefaultAsync();

        if (stockTicket == null)
            throw new KeyNotFoundException($"Khong tim thay phieu kiem ke voi ID: {id}");

        if (stockTicket.Status == "CANCELLED")
            throw new BusinessException("Cannot update cancelled ticket", "Phieu da bi huy. Khong the chinh sua.");

        if (stockTicket.Status == "COMPLETED")
            throw new BusinessException("Cannot update completed ticket", "Phieu da duyet. Khong the chinh sua.");

        if (dto.Note != null) stockTicket.Notes = dto.Note;
        if (dto.Reason != null) stockTicket.Reason = dto.Reason;
        if (dto.AssigneeUserId != null) stockTicket.AssigneeUserId = dto.AssigneeUserId;

        await _context.SaveChangesAsync();
        return new ApiResponse<InventoryCheckResponseDto> { Success = true, Message = "Inventory check updated successfully", Data = MapToInventoryCheckResponse(stockTicket) };
    }

    public async Task<ApiResponse<InventoryCheckResponseDto>> FillActualQuantitiesAsync(ClaimsPrincipal user, Guid id, FillActualQuantitiesDto dto, Guid? branchId)
    {
        var currentUserId = GetCurrentUserId(user);
        var stockTicketQuery = _context.StockTickets
            .Include(st => st.StockTicketItems)
            .Where(st => st.StockTicketId == id && st.TicketType == "INVENTORY_CHECK");

        if (!IsOwner(user))
        {
            if (branchId == null)
                throw new UnauthorizedAccessException("JWT token is missing or invalid");
            stockTicketQuery = stockTicketQuery.Where(st => st.BranchId == branchId.Value);
        }

        var stockTicket = await stockTicketQuery.FirstOrDefaultAsync();

        if (stockTicket == null)
            throw new KeyNotFoundException($"Khong tim thay phieu kiem ke voi ID: {id}");

        if (stockTicket.Status == "CANCELLED")
            throw new BusinessException("Cannot fill quantities for cancelled ticket", "Phieu da bi huy.");

        if (stockTicket.Status == "COMPLETED")
            throw new BusinessException("Cannot fill quantities for completed ticket", "Phieu da duyet.");

        if (dto.Quantities == null || dto.Quantities.Count == 0)
            throw new BusinessException("Validation failed", "Danh sach so luong khong duoc rong.");

        foreach (var qtyItem in dto.Quantities)
        {
            var ticketItem = stockTicket.StockTicketItems.FirstOrDefault(ti => ti.TicketItemId == qtyItem.TicketItemId);
            if (ticketItem != null)
            {
                ticketItem.ActualQuantity = qtyItem.ActualQuantity;
                ticketItem.Discrepancy = qtyItem.ActualQuantity - ticketItem.SystemQuantity;
                if (!string.IsNullOrWhiteSpace(qtyItem.DiscrepancyReason))
                    ticketItem.Notes = qtyItem.DiscrepancyReason;
            }
        }

        // Sau khi dien so luong, phieu chuyen Draft -> PENDING (cho duyet) theo contract FE.
        if (stockTicket.Status == "DRAFT")
            stockTicket.Status = "PENDING";

        await _context.SaveChangesAsync();
        return new ApiResponse<InventoryCheckResponseDto> { Success = true, Message = "Actual quantities filled successfully", Data = MapToInventoryCheckResponse(stockTicket) };
    }

    public async Task<ApiResponse<object>> ApproveInventoryCheckAsync(ClaimsPrincipal user, Guid id, Guid? branchId)
    {
        var currentUserId = GetCurrentUserId(user);

        using var transaction = await _context.Database.BeginTransactionAsync();
        try
        {
            var stockTicketQuery = _context.StockTickets
                .Include(st => st.StockTicketItems).ThenInclude(item => item.BranchProduct)
                .Where(st => st.StockTicketId == id && st.TicketType == "INVENTORY_CHECK");

            if (!IsOwner(user))
            {
                if (branchId == null)
                    throw new UnauthorizedAccessException("JWT token is missing or invalid");
                stockTicketQuery = stockTicketQuery.Where(st => st.BranchId == branchId.Value);
            }

            var stockTicket = await stockTicketQuery.FirstOrDefaultAsync();

            if (stockTicket == null)
                throw new KeyNotFoundException($"Khong tim thay phieu kiem ke voi ID: {id}");

            if (stockTicket.Status == "COMPLETED")
                throw new BusinessException("Ticket already approved", "Phieu da duoc duyet.");

            if (stockTicket.Status == "CANCELLED")
                throw new BusinessException("Cannot approve cancelled ticket", "Phieu da bi huy.");

            var missingActuals = stockTicket.StockTicketItems.Where(i => i.ActualQuantity == null).ToList();
            if (missingActuals.Any())
                throw new BusinessException("Cannot approve: some items still lack actual quantities", $"Con {missingActuals.Count} san pham chua nhap so luong thuc te.");

            // Khôi phục (bi mat o commit 68b2643): duyet kiem ke sinh phieu doi ung
            // ADJ-* (BALANCE_ADJUST -> hien o Nhap kho) cho tang va DAM-* (WRITE_OFF -> hien o Xuat kho) cho giam.
            var positiveItems = new List<StockTicketItem>();
            var negativeItems = new List<StockTicketItem>();

            foreach (var item in stockTicket.StockTicketItems)
            {
                var qtyChange = item.ActualQuantity - item.SystemQuantity;

                await _context.Database.ExecuteSqlInterpolatedAsync($@"
                    UPDATE branch_products
                    SET actual_stock = {item.ActualQuantity},
                        available_stock = available_stock + {qtyChange}
                    WHERE branch_product_id = {item.BranchProductId}");

                var updatedBp = await _context.BranchProducts.FirstOrDefaultAsync(bp => bp.BranchProductId == item.BranchProductId);

                var ledger = new InventoryLedger
                {
                    LedgerId = Guid.NewGuid(),
                    BranchId = stockTicket.BranchId,
                    BranchProductId = item.BranchProductId,
                    DocType = "INVENTORY_CHECK",
                    DocId = stockTicket.StockTicketId,
                    DocCode = stockTicket.TicketCode,
                    TransactionTime = DateTime.UtcNow,
                    QtyChange = qtyChange,
                    UnitCostPrice = Math.Round(item.UnitPrice ?? 0, 4),
                    TotalCostValue = Math.Round(qtyChange * (item.UnitPrice ?? 0), 4),
                    StockAfter = updatedBp?.ActualStock ?? 0,
                    AvgCostAfter = Math.Round(updatedBp?.CostPrice ?? (item.UnitPrice ?? 0), 4),
                    CreatedAt = DateTime.UtcNow
                };
                _context.InventoryLedgers.Add(ledger);

                if (qtyChange > 0)
                {
                    positiveItems.Add(new StockTicketItem
                    {
                        TicketItemId = Guid.NewGuid(),
                        BranchProductId = item.BranchProductId,
                        SystemQuantity = item.SystemQuantity,
                        ActualQuantity = item.ActualQuantity,
                        Discrepancy = qtyChange,
                        UnitPrice = item.UnitPrice,
                        UnitName = item.UnitName,
                        WarrantyPeriod = item.WarrantyPeriod,
                        WarrantyUnit = item.WarrantyUnit
                    });
                }
                else if (qtyChange < 0)
                {
                    negativeItems.Add(new StockTicketItem
                    {
                        TicketItemId = Guid.NewGuid(),
                        BranchProductId = item.BranchProductId,
                        SystemQuantity = item.SystemQuantity,
                        ActualQuantity = item.ActualQuantity,
                        Discrepancy = Math.Abs(qtyChange),
                        UnitPrice = item.UnitPrice,
                        UnitName = item.UnitName,
                        WarrantyPeriod = item.WarrantyPeriod,
                        WarrantyUnit = item.WarrantyUnit
                    });
                }
            }

            var currentTime = UtcNow();

            if (positiveItems.Any())
            {
                var inwardTicket = new StockTicket
                {
                    StockTicketId = Guid.NewGuid(),
                    TicketCode = $"ADJ-{currentTime:yyyyMMddHHmmss}",
                    BranchId = stockTicket.BranchId,
                    UserId = currentUserId.Value,
                    TicketType = "BALANCE_ADJUST",
                    Status = "COMPLETED",
                    Reason = "Cân bằng kho (tăng) từ phiếu kiểm kê",
                    Notes = $"Tự động tạo từ phiếu kiểm kê {stockTicket.TicketCode}",
                    CreatedAt = currentTime,
                    CompletedAt = currentTime,
                    ConfirmedBy = currentUserId,
                    TotalAmount = positiveItems.Sum(x => x.Discrepancy * (x.UnitPrice ?? 0))
                };
                _context.StockTickets.Add(inwardTicket);
                foreach (var pi in positiveItems)
                {
                    pi.StockTicketId = inwardTicket.StockTicketId;
                    _context.StockTicketItems.Add(pi);
                }
            }

            if (negativeItems.Any())
            {
                var outwardTicket = new StockTicket
                {
                    StockTicketId = Guid.NewGuid(),
                    TicketCode = $"DAM-{currentTime:yyyyMMddHHmmss}",
                    BranchId = stockTicket.BranchId,
                    UserId = currentUserId.Value,
                    TicketType = "WRITE_OFF",
                    Status = "COMPLETED",
                    Reason = "Cân bằng kho (giảm) từ phiếu kiểm kê",
                    Notes = $"Tự động tạo từ phiếu kiểm kê {stockTicket.TicketCode}",
                    CreatedAt = currentTime.AddSeconds(1), // tránh trùng timestamp
                    CompletedAt = currentTime.AddSeconds(1),
                    ConfirmedBy = currentUserId,
                    TotalAmount = negativeItems.Sum(x => x.Discrepancy * (x.UnitPrice ?? 0))
                };
                _context.StockTickets.Add(outwardTicket);
                foreach (var ni in negativeItems)
                {
                    ni.StockTicketId = outwardTicket.StockTicketId;
                    _context.StockTicketItems.Add(ni);
                }
            }

            stockTicket.Status = "COMPLETED";
            stockTicket.CompletedAt = DateTime.UtcNow;
            stockTicket.ConfirmedBy = currentUserId;

            await _context.SaveChangesAsync();
            await transaction.CommitAsync();

            return new ApiResponse<object>
            {
                Success = true,
                Message = "Inventory check approved and stock updated successfully.",
                Data = new { TicketId = stockTicket.StockTicketId, TicketCode = stockTicket.TicketCode, Status = stockTicket.Status }
            };
        }
        catch (BusinessException) { throw; }
        catch (UnauthorizedAccessException) { throw; }
        catch (KeyNotFoundException) { throw; }
        catch
        {
            await transaction.RollbackAsync();
            throw;
        }
    }

    public async Task<ApiResponse<object>> RejectOrRequestRecountAsync(ClaimsPrincipal user, Guid id, RejectOrRecountDto dto, Guid? branchId)
    {
        var currentUserId = GetCurrentUserId(user);
        if (!currentUserId.HasValue)
            throw new UnauthorizedAccessException("Khong the xac dinh nguoi dung tu token.");

        using var transaction = await _context.Database.BeginTransactionAsync();
        try
        {
            var stockTicketQuery = _context.StockTickets
                .Where(st => st.StockTicketId == id && st.TicketType == "INVENTORY_CHECK");

            if (!IsOwner(user))
            {
                if (branchId == null)
                    throw new UnauthorizedAccessException("JWT token is missing or invalid");
                stockTicketQuery = stockTicketQuery.Where(st => st.BranchId == branchId.Value);
            }

            var stockTicket = await stockTicketQuery.FirstOrDefaultAsync();

            if (stockTicket == null)
                throw new KeyNotFoundException($"Khong tim thay phieu kiem ke voi ID: {id}");

            if (stockTicket.Status == "CANCELLED")
                throw new BusinessException("Cannot reject/recount cancelled ticket", "Phieu da bi huy.");

            // Dem lai: ve DRAFT de FE hien o nhap so luong; tu choi: REJECTED.
            stockTicket.Status = dto.IsRecount ? "DRAFT" : "REJECTED";
            if (dto.IsRecount)
            {
                // Reset gia tri dem de nguoi phu trach nhap lai tu dau.
                var items = await _context.StockTicketItems
                    .Where(ti => ti.StockTicketId == stockTicket.StockTicketId).ToListAsync();
                foreach (var it in items) { it.ActualQuantity = 0m; it.Discrepancy = 0m; }
            }
            stockTicket.Notes = dto.Note ?? stockTicket.Notes;

            await _context.SaveChangesAsync();
            await transaction.CommitAsync();

            return new ApiResponse<object>
            {
                Success = true,
                Message = dto.IsRecount
                    ? "Yeu cau kiem ke lai thanh cong. Phieu tra ve trang thai PENDING."
                    : "Tu choi phieu kiem ke thanh cong.",
                Data = new { TicketId = stockTicket.StockTicketId, TicketCode = stockTicket.TicketCode, Status = stockTicket.Status }
            };
        }
        catch
        {
            await transaction.RollbackAsync();
            throw;
        }
    }

    public async Task<ApiResponse<object>> CancelInventoryCheckAsync(ClaimsPrincipal user, Guid id, CancelTicketDto dto, Guid? branchId)
    {
        var currentUserId = GetCurrentUserId(user);
        if (!currentUserId.HasValue)
            throw new UnauthorizedAccessException("Khong the xac dinh nguoi dung tu token.");

        using var transaction = await _context.Database.BeginTransactionAsync();
        try
        {
            var stockTicketQuery = _context.StockTickets
                .Where(st => st.StockTicketId == id && st.TicketType == "INVENTORY_CHECK");

            if (!IsOwner(user))
            {
                if (branchId == null)
                    throw new UnauthorizedAccessException("JWT token is missing or invalid");
                stockTicketQuery = stockTicketQuery.Where(st => st.BranchId == branchId.Value);
            }

            var stockTicket = await stockTicketQuery.FirstOrDefaultAsync();

            if (stockTicket == null)
                throw new KeyNotFoundException($"Khong tim thay phieu kiem ke voi ID: {id}");

            if (stockTicket.Status?.ToUpperInvariant() == "CANCELLED")
                throw new BusinessException("Ticket already cancelled", "Phieu da duoc huy truoc do.");

            stockTicket.Status = "CANCELLED";
            stockTicket.CancelledAt = DateTime.UtcNow;
            stockTicket.CancelledBy = currentUserId;
            stockTicket.CancelReason = dto?.CancelReason;

            await _context.SaveChangesAsync();
            await transaction.CommitAsync();

            return new ApiResponse<object>
            {
                Success = true,
                Message = "Inventory check cancelled successfully.",
                Data = new { TicketId = stockTicket.StockTicketId, TicketCode = stockTicket.TicketCode, Status = stockTicket.Status }
            };
        }
        catch
        {
            await transaction.RollbackAsync();
            throw;
        }
    }

    public async Task<ApiResponse<InventoryCheckResponseDto>> UpdateDiscrepancyReasonsAsync(ClaimsPrincipal user, Guid id, UpdateDiscrepancyReasonsDto dto, Guid? branchId)
    {
        var stockTicketQuery = _context.StockTickets
            .Include(st => st.StockTicketItems)
            .Where(st => st.StockTicketId == id && st.TicketType == "INVENTORY_CHECK");

        if (!IsOwner(user))
        {
            if (branchId == null)
                throw new UnauthorizedAccessException("JWT token is missing or invalid");
            stockTicketQuery = stockTicketQuery.Where(st => st.BranchId == branchId.Value);
        }

        var stockTicket = await stockTicketQuery.FirstOrDefaultAsync();

        if (stockTicket == null)
            throw new KeyNotFoundException($"Khong tim thay phieu kiem ke voi ID: {id}");

        if (stockTicket.Status == "CANCELLED")
            throw new BusinessException("Cannot update reasons for cancelled ticket", "Phieu da bi huy.");

        foreach (var reasonItem in dto.DiscrepancyReasons)
        {
            var ticketItem = stockTicket.StockTicketItems.FirstOrDefault(ti => ti.TicketItemId == reasonItem.TicketItemId);
            if (ticketItem != null)
                ticketItem.Notes = string.IsNullOrWhiteSpace(reasonItem.Reason) ? null : reasonItem.Reason.Trim();
        }

        await _context.SaveChangesAsync();
        return new ApiResponse<InventoryCheckResponseDto> { Success = true, Message = "Discrepancy reasons updated successfully", Data = MapToInventoryCheckResponse(stockTicket) };
    }

    public async Task<string> GetPrintHtmlAsync(ClaimsPrincipal user, Guid id, Guid? branchId)
    {
        var ticket = await _context.StockTickets
            .Include(t => t.Branch)
            .Include(t => t.StockTicketItems).ThenInclude(i => i.BranchProduct).ThenInclude(bp => bp.Product)
            .FirstOrDefaultAsync(t => t.StockTicketId == id && t.BranchId == branchId.Value && t.TicketType == "INVENTORY_CHECK");

        if (ticket == null)
            throw new KeyNotFoundException($"No inventory check with ID: {id}");

        var items = ticket.StockTicketItems?.Select(i => new
        {
            i.BranchProduct?.Product?.ProductCode,
            i.BranchProduct?.Product?.ProductName,
            Unit = i.BranchProduct?.Product?.BaseUnit,
            SystemQty = i.SystemQuantity,
            ActualQty = i.ActualQuantity,
            Discrepancy = i.Discrepancy,
            Reason = i.Notes
        }).ToList() ?? new();

        var html = $@"<!DOCTYPE html>
<html>
<head>
<meta charset=""utf-8"">
<title>Phieu Kiem Ke Kho - {ticket.TicketCode}</title>
<style>
body {{ font-family: monospace; font-size: 12px; margin: 20px; }}
h1 {{ text-align: center; }}
table {{ width: 100%; border-collapse: collapse; margin-top: 10px; }}
th, td {{ border: 1px solid #000; padding: 5px; text-align: left; }}
th {{ background: #f0f0f0; }}
</style>
</head>
<body>
<h1>PHIEU KIEM KE KHO</h1>
<p><strong>Ma phieu:</strong> {ticket.TicketCode}</p>
<p><strong>Chi nhanh:</strong> {ticket.Branch?.BranchName}</p>
<p><strong>Ngay tao:</strong> {ticket.CreatedAt:yyyy-MM-dd HH:mm}</p>
<p><strong>Trang thai:</strong> {ticket.Status}</p>
<table>
<tr><th>STT</th><th>Ma SP</th><th>Ten SP</th><th>Don vi</th><th>SL He thong</th><th>SL Thuc te</th><th>Chenh lech</th><th>Ghi chu</th></tr>";

        var stt = 1;
        foreach (var item in items)
        {
            html += $@"<tr>
<td>{stt++}</td>
<td>{item.ProductCode}</td>
<td>{item.ProductName}</td>
<td>{item.Unit}</td>
<td>{item.SystemQty}</td>
<td>{item.ActualQty}</td>
<td>{item.Discrepancy}</td>
<td>{item.Reason}</td>
</tr>";
        }

        html += $@"</table>
<p><strong>Ghi chu:</strong> {ticket.Notes ?? ""}</p>
<p style=""margin-top:40px"">Ky ten: __________________</p>
</body>
</html>";

        return html;
    }

    public async Task<ApiResponse<object>> GetCountersAsync(ClaimsPrincipal user, Guid? branchId)
    {
        var query = _context.StockTickets.Where(st => st.TicketType == "INVENTORY_CHECK");
        if (branchId.HasValue)
            query = query.Where(st => st.BranchId == branchId.Value);

        var pending = await query.CountAsync(st => st.Status == "PENDING");
        var completed = await query.CountAsync(st => st.Status == "COMPLETED");
        var rejected = await query.CountAsync(st => st.Status == "REJECTED");
        var cancelled = await query.CountAsync(st => st.Status == "CANCELLED");

        return new ApiResponse<object>
        {
            Success = true,
            Message = "Counters retrieved successfully",
            Data = new { Pending = pending, Completed = completed, Rejected = rejected, Cancelled = cancelled, Total = pending + completed + rejected + cancelled }
        };
    }

    public async Task<ApiResponse<object>> GetAssigneesAsync(ClaimsPrincipal user, Guid? branchId)
    {
        // FE loc danh sach nhan vien duoc cap quyen dem kiem ke (STOCK_CHECK_COUNT) trong chi nhanh hien tai.
        var query = _context.Users
            .AsNoTracking()
            .Include(u => u.Roles).ThenInclude(r => r.Permissions)
            .Include(u => u.UserPermissions).ThenInclude(up => up.Permission)
            .Where(u => u.IsActive == 1 && u.Status != "DELETED" && u.DeletedAt == null);

        if (branchId.HasValue)
            query = query.Where(u => u.DefaultBranchId == branchId.Value
                || _context.StaffAssignments.Any(sa => sa.UserId == u.UserId && sa.BranchId == branchId.Value));

        var users = await query.ToListAsync();
        var assignees = users.Where(u =>
        {
            var roleCodes = u.Roles.SelectMany(r => r.Permissions).Select(p => p.PermissionCode).ToHashSet();
            var denied = u.UserPermissions.Where(up => up.IsGranted == false).Select(up => up.Permission?.PermissionCode ?? "").ToHashSet();
            var allowed = u.UserPermissions.Where(up => up.IsGranted != false).Select(up => up.Permission?.PermissionCode ?? "").ToHashSet();
            return (roleCodes.Union(allowed).Except(denied)).Contains("STOCK_CHECK_COUNT");
        })
        .Select(u => new { UserId = u.UserId, FullName = u.FullName, Email = u.Email, IsActive = u.IsActive, Status = u.Status })
        .OrderBy(u => u.FullName)
        .ToList();

        return new ApiResponse<object> { Success = true, Message = "Assignees retrieved successfully", Data = assignees };
    }

    public async Task<ApiResponse<object>> GetNotificationsAsync(ClaimsPrincipal user, Guid? branchId)
    {
        if (!branchId.HasValue)
            throw new BusinessException("Khong xac dinh duoc chi nhanh.");

        var completedChecks = await _context.StockTickets
            .Where(st => st.TicketType == "INVENTORY_CHECK" && st.Status == "COMPLETED")
            .OrderByDescending(st => st.CompletedAt)
            .Take(20)
            .Select(st => new
            {
                st.StockTicketId,
                st.TicketCode,
                st.CompletedAt,
                DiscrepancyCount = st.StockTicketItems.Count(i => i.Discrepancy != 0)
            })
            .ToListAsync();

        return new ApiResponse<object>
        {
            Success = true,
            Message = "Notifications retrieved successfully",
            Data = completedChecks
        };
    }

    public async Task<ApiResponse<object>> MarkNotificationsAsReadAsync(ClaimsPrincipal user, List<Guid> notificationIds, Guid? branchId)
    {
        return new ApiResponse<object>
        {
            Success = true,
            Message = $"Marked {notificationIds?.Count ?? 0} notifications as read.",
            Data = new { Count = notificationIds?.Count ?? 0 }
        };
    }

    // ===== Private helpers =====

    private InventoryCheckResponseDto MapToInventoryCheckResponse(StockTicket stockTicket)
    {
        return new InventoryCheckResponseDto
        {
            TicketId = stockTicket.StockTicketId,
            TicketCode = stockTicket.TicketCode ?? string.Empty,
            Status = stockTicket.Status ?? string.Empty,
            BranchId = stockTicket.BranchId,
            CreatedByUserId = stockTicket.UserId,
            CreatedByUserName = stockTicket.User?.FullName ?? stockTicket.User?.Username,
            AssigneeUserId = stockTicket.AssigneeUserId,
            AssigneeUserName = stockTicket.AssigneeUser?.FullName ?? stockTicket.AssigneeUser?.Username,
            TotalProducts = stockTicket.StockTicketItems?.Count ?? 0,
            // Tong chech lech co nghia sau khi dem xong (PENDING) hoac duyet (COMPLETED); DRAFT/CANCELLED = null -> FE hien '---'.
            TotalDiscrepancy = stockTicket.Status == "COMPLETED" || stockTicket.Status == "PENDING"
                ? stockTicket.StockTicketItems?.Sum(i => i.Discrepancy)
                : (decimal?)null,
            Notes = stockTicket.Notes,
            CreatedAt = stockTicket.CreatedAt ?? DateTime.UtcNow,
            CancelledAt = stockTicket.CancelledAt,
            CancelledByUserId = stockTicket.CancelledBy,
            CancelledReason = stockTicket.CancelReason,
            Details = stockTicket.StockTicketItems?.Select(item => new InventoryCheckDetailDto
            {
                DetailId = item.TicketItemId,
                ProductId = item.BranchProduct?.ProductId ?? Guid.Empty,
                ProductCode = item.BranchProduct?.Product?.ProductCode ?? string.Empty,
                ProductName = item.BranchProduct?.Product?.ProductName ?? string.Empty,
                SystemQuantity = (int)item.SystemQuantity,
                CurrentActualStock = item.BranchProduct?.ActualStock ?? item.SystemQuantity,
                ActualQuantity = (int)item.ActualQuantity,
                Discrepancy = (int)item.Discrepancy,
                // actual_quantity NOT NULL nen dung trang thai phieu de biet da dem hay chua.
                IsCounted = stockTicket.Status == "PENDING" || stockTicket.Status == "COMPLETED",
                ReasonNote = item.Notes,
                UnitName = item.UnitName ?? item.BranchProduct?.Product?.BaseUnit
            }).ToList() ?? new()
        };
    }
}
