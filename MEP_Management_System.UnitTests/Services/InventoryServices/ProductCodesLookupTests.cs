using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AutoMapper;
using MEP_Management_System.Exceptions;
using MEP_Management_System.Models;
using MEP_Management_System.Services;
using MEP_Management_System.Services.InventoryServices;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;

namespace MEP_Management_System.UnitTests.Services.InventoryServices
{
    public class ProductCodesLookupTests
    {
        [Fact]
        public async Task LookupByCodes_RejectsCodesLongerThanTheDatabaseLimit()
        {
            var options = new DbContextOptionsBuilder<MEPDatabaseContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options;
            using var context = new MEPDatabaseContext(options);
            var service = new ProductServiceImpl(
                context,
                Mock.Of<ICurrentBranchAccessor>(),
                Mock.Of<IMapper>());

            await Assert.ThrowsAsync<BusinessException>(() => service.LookupProductsByCodesAsync(
                new System.Security.Claims.ClaimsPrincipal(),
                Guid.NewGuid(),
                new List<string> { new string('A', 51) }));
        }

        [Fact]
        public async Task LookupByCodes_FindsProductsBeyondFirstLookupPage_OnlyForRequestedBranch()
        {
            var options = new DbContextOptionsBuilder<MEPDatabaseContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options;
            var branchId = Guid.NewGuid();
            var otherBranchId = Guid.NewGuid();

            using var context = new MEPDatabaseContext(options);
            var products = Enumerable.Range(1, 501)
                .Select(index => new Product
                {
                    ProductId = Guid.NewGuid(),
                    ProductCode = $"SKU-{index:000}",
                    ProductName = $"Product {index:000}",
                    BaseUnit = "Cái",
                    Status = 1
                })
                .ToList();
            var globalProduct = new Product
            {
                ProductId = Guid.NewGuid(),
                ProductCode = "SKU-GLOBAL",
                ProductName = "Global product",
                BaseUnit = "Cái",
                Status = 1
            };
            var otherBranchProduct = new Product
            {
                ProductId = Guid.NewGuid(),
                ProductCode = "SKU-OTHER",
                ProductName = "Other branch product",
                BaseUnit = "Cái",
                Status = 1,
                BranchId = otherBranchId
            };
            context.Products.AddRange(products);
            context.Products.AddRange(globalProduct, otherBranchProduct);
            context.BranchProducts.AddRange(products.Select(product => new BranchProduct
            {
                BranchProductId = Guid.NewGuid(),
                BranchId = branchId,
                ProductId = product.ProductId,
                Product = product,
                IsActive = 1
            }));
            context.BranchProducts.Add(new BranchProduct
            {
                BranchProductId = Guid.NewGuid(),
                BranchId = otherBranchId,
                ProductId = products[500].ProductId,
                Product = products[500],
                IsActive = 1
            });
            await context.SaveChangesAsync();

            var service = new ProductServiceImpl(
                context,
                Mock.Of<ICurrentBranchAccessor>(),
                Mock.Of<IMapper>());

            var result = await service.LookupProductsByCodesAsync(
                new System.Security.Claims.ClaimsPrincipal(),
                branchId,
                new List<string> { " sku-501 ", "SKU-GLOBAL", "SKU-OTHER", "SKU-MISSING" });

            Assert.True(result.Success);
            var matches = result.Data!;
            var match = Assert.Single(matches.Where(item => item.ProductCode == "SKU-501"));
            Assert.Equal(products[500].ProductId, match.ProductId);
            Assert.Equal(products[500].ProductCode, match.ProductCode);
            var globalMatch = Assert.Single(matches.Where(item => item.ProductCode == "SKU-GLOBAL"));
            Assert.Equal(globalProduct.ProductId, globalMatch.ProductId);
            Assert.Null(globalMatch.BranchProductId);
            Assert.DoesNotContain(matches, item => item.ProductCode == "SKU-OTHER");
            Assert.Equal(503, await context.Products.CountAsync());
        }
    }
}
