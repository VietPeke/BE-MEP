using System;
using System.IO;
using System.Threading.Tasks;
using ClosedXML.Excel;
using MEP_Management_System.DTOs.InventoryDTOs;
using MEP_Management_System.Models;
using MEP_Management_System.Services;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;

namespace MEP_Management_System.UnitTests.Services
{
    public class InwardInventoryExcelServiceTests
    {
        [Fact]
        public async Task ParseAndValidateExcelAsync_AcceptsStockImportTemplateWith5422Rows()
        {
            var options = new DbContextOptionsBuilder<MEPDatabaseContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options;

            using var context = new MEPDatabaseContext(options);
            var service = new InwardInventoryExcelService(context, Mock.Of<ICurrentBranchAccessor>());
            using var workbook = new XLWorkbook();
            var worksheet = workbook.Worksheets.Add("Nhập kho");

            string[] headers = { "STT", "Mã hàng", "Tên hàng", "ĐVT", "Số lượng", "Đơn giá nhập" };
            for (var column = 0; column < headers.Length; column++)
                worksheet.Cell(1, column + 1).Value = headers[column];

            const int rowCount = 5422;
            for (var row = 0; row < rowCount; row++)
            {
                worksheet.Cell(row + 2, 1).Value = row + 1;
                worksheet.Cell(row + 2, 2).Value = $"SKU-{row + 1:D5}";
                worksheet.Cell(row + 2, 3).Value = $"Sản phẩm {row + 1}";
                worksheet.Cell(row + 2, 4).Value = "Cái";
                worksheet.Cell(row + 2, 5).Value = 1;
                worksheet.Cell(row + 2, 6).Value = 1000;
            }

            using var stream = new MemoryStream();
            workbook.SaveAs(stream);
            stream.Position = 0;

            var preview = await service.ParseAndValidateExcelAsync(
                stream,
                "nhap_kho_5423_sp_hoangviet.xlsx",
                new InwardInventoryExcelUploadDto { BranchId = Guid.NewGuid() },
                Guid.NewGuid());

            Assert.Empty(preview.Errors);
            Assert.Equal(rowCount, preview.TotalRows);
            Assert.Equal(rowCount, preview.ValidRows.Count);
            Assert.Equal(rowCount, await context.Products.CountAsync());
            Assert.Equal("Cái", (await context.Products.FirstAsync()).BaseUnit);
        }
    }
}
