using System.Security.Claims;
using MEP_Management_System.DTOs.InventoryDTOs;
using MEP_Management_System.Hubs;
using MEP_Management_System.Models;
using MEP_Management_System.Services;
using MEP_Management_System.Services.InventoryServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.AspNetCore.SignalR;
using Moq;
using Npgsql;

namespace MEP_Management_System.UnitTests.Services;

public class InwardInventoryServiceTests
{
    [Fact]
    public void BuildInventoryUpdateBatch_CreatesOneOrderedCommandPerTicketItem()
    {
        using var connection = new NpgsqlConnection("Host=localhost;Database=test;Username=test");
        var updates = Enumerable.Range(0, 5421)
            .Select(index => (
                Item: new StockTicketItem
                {
                    BranchProductId = Guid.NewGuid(),
                    Discrepancy = index + 1
                },
                UnitPrice: 125m))
            .ToList();

        using var batch = InwardInventoryServiceImpl.BuildInventoryUpdateBatch(
            connection,
            null,
            "PURCHASE",
            updates);

        Assert.Equal(updates.Count, batch.BatchCommands.Count);
        Assert.Contains("RETURNING actual_stock, cost_price", batch.BatchCommands[0].CommandText);
        Assert.Equal(updates[0].Item.BranchProductId, batch.BatchCommands[0].Parameters["branchProductId"].Value);
        Assert.Equal(updates[^1].Item.BranchProductId, batch.BatchCommands[^1].Parameters["branchProductId"].Value);
    }

    [Fact]
    public void BuildInventoryUpdateBatch_DoesNotRecalculateCostForCustomerReturns()
    {
        using var connection = new NpgsqlConnection("Host=localhost;Database=test;Username=test");
        var updates = new List<(StockTicketItem Item, decimal UnitPrice)>
        {
            (new StockTicketItem { BranchProductId = Guid.NewGuid(), Discrepancy = 2 }, 125m)
        };

        using var batch = InwardInventoryServiceImpl.BuildInventoryUpdateBatch(
            connection,
            null,
            "CUSTOMER_RETURN",
            updates);

        Assert.DoesNotContain("cost_price =", batch.BatchCommands[0].CommandText);
        Assert.DoesNotContain("unitPrice", batch.BatchCommands[0].Parameters.Select(parameter => parameter.ParameterName));
    }

    [Fact]
    public async Task CreateInwardInventory_UsesCurrentBranchInsteadOfUsersDefaultBranch()
    {
        var options = new DbContextOptionsBuilder<MEPDatabaseContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;

        using var context = new MEPDatabaseContext(options);
        var userId = Guid.NewGuid();
        var defaultBranchId = Guid.NewGuid();
        var currentBranchId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        context.Users.Add(new User { UserId = userId, DefaultBranchId = defaultBranchId });
        context.Suppliers.Add(new Supplier
        {
            SupplierId = supplierId,
            SupplierName = "Test supplier",
            Status = 1
        });
        await context.SaveChangesAsync();

        var currentBranch = new Mock<ICurrentBranchAccessor>();
        currentBranch.Setup(accessor => accessor.GetBranchId()).Returns(currentBranchId);
        var hub = new Mock<IHubContext<InventoryHub>>();
        var clients = new Mock<IHubClients>();
        var client = new Mock<IClientProxy>();
        hub.SetupGet(value => value.Clients).Returns(clients.Object);
        clients.Setup(value => value.Group(It.IsAny<string>())).Returns(client.Object);
        client
            .Setup(value => value.SendCoreAsync(
                It.IsAny<string>(),
                It.IsAny<object[]>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var service = new InwardInventoryServiceImpl(
            context,
            currentBranch.Object,
            hub.Object,
            new InwardInventoryQueryService(context, currentBranch.Object));
        var user = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
            new Claim("branchId", currentBranchId.ToString())
        }));

        await service.CreateInwardInventoryAsync(user, new InwardInventoryCreateDto
        {
            InwardType = InwardInventoryType.Purchase,
            SupplierId = supplierId,
            Items = new List<InwardInventoryItemDto>
            {
                new()
                {
                    Quantity = 1,
                    NewProduct = new NewProductInQuickInwardDto
                    {
                        ProductCode = "NEW-1",
                        ProductName = "New product"
                    }
                }
            }
        }, null);

        var ticket = await context.StockTickets.SingleAsync();
        Assert.Equal(currentBranchId, ticket.BranchId);
    }

    [Fact]
    public async Task CreateInwardInventory_RenamesDeletedProductsWithOneSaveForWholeBatch()
    {
        var saveCounter = new SaveChangesCounter();
        var options = new DbContextOptionsBuilder<MEPDatabaseContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .AddInterceptors(saveCounter)
            .Options;

        using var context = new MEPDatabaseContext(options);
        var userId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var count = 8;

        context.Users.Add(new User { UserId = userId, DefaultBranchId = branchId });
        context.Suppliers.Add(new Supplier
        {
            SupplierId = supplierId,
            SupplierName = "Test supplier",
            Status = 1
        });
        context.Products.AddRange(Enumerable.Range(1, count).Select(index => new Product
        {
            ProductId = Guid.NewGuid(),
            ProductCode = $"OLD-{index}",
            ProductName = $"Deleted product {index}",
            Status = -1
        }));
        await context.SaveChangesAsync();
        saveCounter.Reset();

        var currentBranch = new Mock<ICurrentBranchAccessor>();
        currentBranch.Setup(accessor => accessor.GetBranchId()).Returns(branchId);
        var hub = new Mock<IHubContext<InventoryHub>>();
        var clients = new Mock<IHubClients>();
        var client = new Mock<IClientProxy>();
        hub.SetupGet(value => value.Clients).Returns(clients.Object);
        clients.Setup(value => value.Group(It.IsAny<string>())).Returns(client.Object);
        client
            .Setup(value => value.SendCoreAsync(
                It.IsAny<string>(),
                It.IsAny<object[]>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var service = new InwardInventoryServiceImpl(
            context,
            currentBranch.Object,
            hub.Object,
            new InwardInventoryQueryService(context, currentBranch.Object));
        var user = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
            new Claim("userId", userId.ToString()),
            new Claim(ClaimTypes.Role, "Owner")
        }));

        var result = await service.CreateInwardInventoryAsync(user, new InwardInventoryCreateDto
        {
            InwardType = InwardInventoryType.Purchase,
            SupplierId = supplierId,
            Items = Enumerable.Range(1, count).Select(index => new InwardInventoryItemDto
            {
                Quantity = 1,
                NewProduct = new NewProductInQuickInwardDto
                {
                    ProductCode = $"OLD-{index}",
                    ProductName = $"Replacement product {index}"
                }
            }).ToList()
        }, branchId);

        Assert.True(result.Success);
        Assert.Equal(4, saveCounter.Count);
        Assert.Equal(count, await context.Products.CountAsync(product => product.Status == 1));
        Assert.Equal(count, await context.StockTicketItems.CountAsync());
    }

    private sealed class SaveChangesCounter : SaveChangesInterceptor
    {
        public int Count { get; private set; }

        public void Reset() => Count = 0;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Count++;
            return ValueTask.FromResult(result);
        }
    }
}
