using System.Threading.Tasks;
using MEP_Management_System.DTOs.AuthenticationDTOs;

namespace MEP_Management_System.Services.AuthServices;

public interface IAuthService
{
    Task<object> LoginAsync(LoginDto dto);
}
