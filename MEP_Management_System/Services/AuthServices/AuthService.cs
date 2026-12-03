using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using AutoMapper;
using MEP_Management_System.DTOs;
using MEP_Management_System.DTOs.AuthenticationDTOs;
using MEP_Management_System.Exceptions;
using MEP_Management_System.Models;
using Microsoft.EntityFrameworkCore;

namespace MEP_Management_System.Services.AuthServices;

public class AuthService : IAuthService
{
    private readonly MEPDatabaseContext _context;
    private readonly JwtHelper _jwtHelper;
    private readonly IMapper _mapper;

    public AuthService(
        MEPDatabaseContext context,
        JwtHelper jwtHelper,
        IMapper mapper)
    {
        _context = context;
        _jwtHelper = jwtHelper;
        _mapper = mapper;
    }

    public async Task<object> LoginAsync(LoginDto dto)
    {
        var user = await _context.Users.FirstOrDefaultAsync(x => x.Email == dto.Email);
        if (user == null)
        {
            throw new BusinessException("Email này chưa được đăng ký.");
        }

        var isCorrectPassword = BCrypt.Net.BCrypt.Verify(dto.Password, user.PasswordHash);
        if (!isCorrectPassword)
        {
            throw new BusinessException("Mật khẩu không chính xác.");
        }

        if (string.Equals(user.Status, "BRANCH_DELETED", StringComparison.OrdinalIgnoreCase))
        {
            throw new BusinessException("Cửa hàng của bạn đã bị xóa. Vui lòng liên hệ quản trị viên để được phân công lại.");
        }

        if (user.IsActive != 1)
        {
            throw new BusinessException("Tài khoản của bạn hiện đang bị khóa.");
        }

        if (string.Equals(user.Status, "DELETED", StringComparison.OrdinalIgnoreCase))
        {
            throw new BusinessException("Tài khoản đã bị xóa. Vui lòng liên hệ Admin.");
        }

        if (!user.IsVerified)
        {
            throw new BusinessException("Tài khoản của bạn chưa được xác thực.");
        }

        var userRoles = await _context.Roles
            .Where(r => r.Users.Any(u => u.UserId == user.UserId))
            .Select(r => r.RoleName)
            .ToListAsync();

        var isOwner = userRoles.Contains("Owner");
        var isAdmin = userRoles.Contains("Admin");

        string? branchIdForToken = null;

        if (isAdmin)
        {
            branchIdForToken = null;
        }
        else if (isOwner)
        {
            // CHỈ lấy chi nhánh user được phân công VÀ đang hoạt động (chưa bị xóa/xóa mềm).
            // KHÔNG fallback sang chi nhánh bất kỳ trong hệ thống — tránh user của chi nhánh đã xóa
            // vẫn vào được một chi nhánh khác.
            var activeBranches = await _context.StaffAssignments
                .Where(sa => sa.UserId == user.UserId && sa.Branch.IsActive == 1)
                .Select(sa => new { sa.Branch.BranchId })
                .ToListAsync();

            Guid? resolved = null;
            if (user.DefaultBranchId.HasValue
                && await _context.Branches.AnyAsync(b => b.BranchId == user.DefaultBranchId.Value && b.IsActive == 1))
            {
                resolved = user.DefaultBranchId.Value;
            }
            else if (activeBranches.Any())
            {
                resolved = activeBranches.First().BranchId;
            }

            if (resolved == null)
                throw new BusinessException("Cửa hàng của bạn đã bị xóa/tạm ngưng hoạt động. Vui lòng liên hệ quản trị viên để được phân công lại.");

            if (user.DefaultBranchId != resolved)
            {
                user.DefaultBranchId = resolved;
                await _context.SaveChangesAsync();
            }
            branchIdForToken = resolved.Value.ToString();
        }
        else
        {
            // Ưu tiên DefaultBranchId nếu chi nhánh đó CÒN hoạt động (chưa bị xóa/xóa mềm).
            Guid? resolved = null;
            if (user.DefaultBranchId.HasValue
                && await _context.Branches.AnyAsync(b => b.BranchId == user.DefaultBranchId.Value && b.IsActive == 1))
            {
                resolved = user.DefaultBranchId.Value;
            }

            if (resolved == null)
            {
                // Tìm phân công thuộc chi nhánh đang hoạt động (bỏ qua chi nhánh đã xóa).
                var activeAssignment = await _context.StaffAssignments
                    .Where(sa => sa.UserId == user.UserId && sa.Branch.IsActive == 1)
                    .OrderByDescending(sa => sa.AssignedAt)
                    .Select(sa => (Guid?)sa.BranchId)
                    .FirstOrDefaultAsync();

                if (activeAssignment.HasValue)
                    resolved = activeAssignment.Value;
            }

            if (resolved == null)
            {
                // Chỉ khi user CHƯA CÓ BẤT KỲ phân công nào mới tạm gán vào chi nhánh đang hoạt động
                // đầu tiên (giữ behavior cũ). Nếu user ĐÃ có phân công nhưng toàn bộ thuộc chi nhánh
                // đã xóa -> KHÔNG fallback, chặn đăng nhập.
                var hasAnyAssignment = await _context.StaffAssignments.AnyAsync(sa => sa.UserId == user.UserId);
                if (!hasAnyAssignment)
                {
                    var firstActiveBranch = await _context.Branches.FirstOrDefaultAsync(b => b.IsActive == 1);
                    if (firstActiveBranch != null)
                    {
                        user.DefaultBranchId = firstActiveBranch.BranchId;
                        _context.StaffAssignments.Add(new StaffAssignment
                        {
                            AssignmentId = Guid.NewGuid(),
                            UserId = user.UserId,
                            BranchId = firstActiveBranch.BranchId,
                            AssignedAt = DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Unspecified)
                        });
                        await _context.SaveChangesAsync();
                        resolved = firstActiveBranch.BranchId;
                    }
                }
            }

            if (resolved == null)
                throw new BusinessException("Cửa hàng của bạn đã bị xóa/tạm ngưng hoạt động. Vui lòng liên hệ quản trị viên để được phân công lại.");

            if (user.DefaultBranchId != resolved)
            {
                user.DefaultBranchId = resolved;
                await _context.SaveChangesAsync();
            }
            branchIdForToken = resolved.Value.ToString();
        }

        var rolePermissions = await _context.Roles
            .Where(r => r.Users.Any(u => u.UserId == user.UserId))
            .SelectMany(r => r.Permissions)
            .Select(p => p.PermissionCode)
            .ToListAsync();

        var userPermissions = await _context.UserPermissions
            .Where(up => up.UserId == user.UserId)
            .Select(up => new { up.Permission.PermissionCode, up.IsGranted })
            .ToListAsync();

        var deniedPermissions = userPermissions
            .Where(up => up.IsGranted == false)
            .Select(up => up.PermissionCode)
            .ToHashSet();

        var allowedUserPermissions = userPermissions
            .Where(up => up.IsGranted != false)
            .Select(up => up.PermissionCode);

        var allPermissions = rolePermissions
            .Union(allowedUserPermissions)
            .Except(deniedPermissions)
            .Distinct()
            .ToList();

        var jwtToken = _jwtHelper.GenerateToken(
            user.UserId,
            user.Username,
            user.FullName,
            userRoles,
            allPermissions,
            branchId: branchIdForToken
        );

        var responseDto = _mapper.Map<UserResponseDto>(user);
        responseDto.Token = jwtToken;
        responseDto.Roles = userRoles;
        responseDto.Permissions = allPermissions;

        return new
        {
            message = "Đăng nhập thành công!",
            roles = userRoles,
            data = responseDto
        };
    }
}
