using Microsoft.EntityFrameworkCore;
using MEP_Management_System.Models;

namespace MEP_Management_System.Services.InventoryServices;

public static class ProductStatusMaintenance
{
    public static async Task<int> DeactivateUnpricedProductsAsync(MEPDatabaseContext context)
    {
        var products = await context.BranchProducts
            .Where(bp => bp.IsActive == 1 && bp.SellPrice <= 0)
            .ToListAsync();

        foreach (var product in products)
        {
            product.IsActive = 0;
            product.DirectSale = 0;
        }

        if (products.Count > 0)
            await context.SaveChangesAsync();

        return products.Count;
    }
}
