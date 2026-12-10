using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using MEP_Management_System.Controllers.InventoryController;
using MEP_Management_System.DTOs;
using MEP_Management_System.DTOs.InventoryDTOs;
using MEP_Management_System.Models;
using MEP_Management_System.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Moq;
using Xunit;

namespace MEP_Management_System.UnitTests.Controllers.InventoryController
{
    public class ReportsControllerTests
    {
        private readonly DbContextOptions<MEPDatabaseContext> _dbContextOptions;
        private readonly Mock<ICurrentBranchAccessor> _mockBranchAccessor;

        public ReportsControllerTests()
        {
            _dbContextOptions = new DbContextOptionsBuilder<MEPDatabaseContext>()
                .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
                .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
                .Options;

            _mockBranchAccessor = new Mock<ICurrentBranchAccessor>();
        }

        private ReportsController CreateController(MEPDatabaseContext context, Guid? userId = null, Guid? branchId = null)
        {
            var reportService = new ReportService(context, _mockBranchAccessor.Object);
            var controller = new ReportsController(context, _mockBranchAccessor.Object, reportService);

            var claims = new List<Claim>();
            if (userId.HasValue)
            {
                claims.Add(new Claim(ClaimTypes.NameIdentifier, userId.Value.ToString()));
            }

            var identity = new ClaimsIdentity(claims, "TestAuthType");
            var claimsPrincipal = new ClaimsPrincipal(identity);

            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = claimsPrincipal }
            };

            if (branchId.HasValue)
            {
                _mockBranchAccessor.Setup(x => x.GetBranchId()).Returns(branchId.Value);
                // Also add user with default branch to ensure it resolves
                if (userId.HasValue)
                {
                    if (!context.Users.Any(u => u.UserId == userId.Value))
                    {
                        context.Users.Add(new User { UserId = userId.Value, DefaultBranchId = branchId.Value });
                        context.SaveChanges();
                    }
                }
            }
            else
            {
                _mockBranchAccessor.Setup(x => x.GetBranchId()).Returns((Guid?)null);
            }

            return controller;
        }        [Theory]
        [InlineData("COMPLETED", 1000000, 1000000, 1)] // Single completed order
        [InlineData("CANCELLED", 1000000, 0, 0)] // Cancelled order shouldn't count towards revenue
        [InlineData("DRAFT", 1000000, 0, 0)] // Draft shouldn't count
        [InlineData("COMPLETED", 0, 0, 1)] // Zero value order
        [InlineData("COMPLETED", 500000, 500000, 1)] // Different amount
        public async Task GetDailyEndReport_CalculatesRevenueCorrectly(string orderStatus, decimal orderAmount, decimal expectedRevenue, int expectedCount)
        {
            using var context = new MEPDatabaseContext(_dbContextOptions);
            var userId = Guid.NewGuid();
            var branchId = Guid.NewGuid();
            
            context.Branches.Add(new Branch { BranchId = branchId, BranchName = "Test Branch" });
            
            context.Orders.Add(new Order
            {
                OrderId = Guid.NewGuid(),
                BranchId = branchId,
                Status = orderStatus,
                TotalAmount = orderAmount,
                CreatedAt = DateTime.UtcNow
            });
            
            await context.SaveChangesAsync();

            var controller = CreateController(context, userId, branchId);
            var request = new DailyEndReportRequestDto { Date = DateTime.UtcNow.Date };

            var result = await controller.GetDailyEndReport(request);

            var okResult = Assert.IsType<OkObjectResult>(result);
            var response = Assert.IsType<ApiResponse<DailyEndReportDto>>(okResult.Value);
            
            Assert.True(response.Success);
            Assert.Equal(expectedRevenue, response.Data.TotalRevenue);
            Assert.Equal(expectedCount, response.Data.TotalOrders);
        }

        [Theory]
        [InlineData(10, 5, true)] // Below min stock -> appears in report
        [InlineData(10, 15, false)] // Above min stock -> doesn't appear
        [InlineData(10, 10, true)] // Equal to min stock -> DOES appear (<= logic)
        [InlineData(50, 0, true)] // Out of stock
        [InlineData(0, 0, true)] // Zero min stock, zero stock -> DOES appear (<= logic)
        public async Task GetLowStockReport_FiltersCorrectly(int minStock, int actualStock, bool expectedInReport)
        {
            using var context = new MEPDatabaseContext(_dbContextOptions);
            var userId = Guid.NewGuid();
            var branchId = Guid.NewGuid();
            
            var productId = Guid.NewGuid();
            context.Products.Add(new Product { ProductId = productId, ProductCode = "TEST", ProductName = "Test" });
            context.BranchProducts.Add(new BranchProduct 
            { 
                BranchProductId = Guid.NewGuid(), 
                BranchId = branchId, 
                ProductId = productId,
                ActualStock = actualStock,
                MinimumStock = minStock,
                IsActive = 1
            });
            
            await context.SaveChangesAsync();

            var controller = CreateController(context, userId, branchId);
            var request = new LowStockReportRequestDto();

            var result = await controller.GetLowStockReport(request);

            var okResult = Assert.IsType<OkObjectResult>(result);
            var response = Assert.IsType<ApiResponse<LowStockReportDto>>(okResult.Value);
            
            Assert.True(response.Success);
            if (expectedInReport)
            {
                Assert.Single(response.Data.Items);
            }
            else
            {
                Assert.Empty(response.Data.Items);
            }
        }

        [Fact]
        public async Task GetStockMovementReport_LedgerSplitsCheckAndDefectiveIntoCorrectColumns()
        {
            using var context = new MEPDatabaseContext(_dbContextOptions);
            var userId = Guid.NewGuid();
            var branchId = Guid.NewGuid();
            var productId = Guid.NewGuid();
            var bpId = Guid.NewGuid();

            context.Branches.Add(new Branch { BranchId = branchId, BranchName = "Test Branch" });
            context.Products.Add(new Product { ProductId = productId, ProductCode = "TEST", ProductName = "Test" });
            // Tồn hiện tại = 10 (trước kỳ) - 4 (bán) - 2 (kiểm kê thiếu) + 3 (cân bằng) + 1 (trả bảo hành) = 8
            context.BranchProducts.Add(new BranchProduct
            {
                BranchProductId = bpId,
                BranchId = branchId,
                ProductId = productId,
                ActualStock = 8,
                CostPrice = 100,
                IsActive = 1
            });

            var beforePeriod = DateTime.UtcNow.Date.AddDays(-20);
            var inPeriod = DateTime.UtcNow.Date.AddDays(-5);
            void AddLedger(string docType, DateTime time, decimal qty) => context.InventoryLedgers.Add(new InventoryLedger
            {
                LedgerId = Guid.NewGuid(),
                BranchId = branchId,
                BranchProductId = bpId,
                DocType = docType,
                DocId = Guid.NewGuid(),
                DocCode = docType,
                TransactionTime = time,
                QtyChange = qty,
                UnitCostPrice = 100,
                TotalCostValue = qty * 100,
                StockAfter = 0,
                AvgCostAfter = 100,
                CreatedAt = time
            });
            AddLedger("PURCHASE", beforePeriod, 10);
            AddLedger("SALE", inPeriod, -4);
            AddLedger("INVENTORY_CHECK", inPeriod, -2);
            AddLedger("BALANCE_ADJUST", inPeriod, 3);
            AddLedger("CUSTOMER_RETURN_DEFECTIVE", inPeriod, 1);
            await context.SaveChangesAsync();

            var controller = CreateController(context, userId, branchId);
            var request = new StockMovementReportRequestDto { FromDate = DateTime.UtcNow.Date.AddDays(-10), ToDate = DateTime.UtcNow.Date };

            var result = await controller.GetStockMovementReport(request);

            var okResult = Assert.IsType<OkObjectResult>(result);
            var response = Assert.IsType<ApiResponse<StockMovementReportDto>>(okResult.Value);
            var item = Assert.Single(response.Data.Items);
            Assert.Equal(10, item.OpeningStock);
            Assert.Equal(1, item.InwardQuantity);
            Assert.Equal(4, item.OutwardQuantity);
            Assert.Equal(1, item.AdjustmentQuantity); // -2 kiểm kê + 3 cân bằng thủ công
            Assert.Equal(100, item.AdjustmentValue);
            Assert.Equal(8, item.ClosingStock);
        }
    }
}

