using crudEbancoDist.Data;
using crudEbancoDist8.Models;
using Microsoft.AspNetCore.Identity;

namespace crudEbancoDist8.Extensions;

public static class ProjectIdentityExtensions
{
    public static IdentityBuilder AddProjectIdentity(this IServiceCollection services) =>
        services.AddIdentityCore<Usuario>(options =>
        {
            options.Password.RequiredLength = 6;
            options.Password.RequireDigit = true;
            options.Password.RequireLowercase = true;
            options.Password.RequireUppercase = true;
            options.Password.RequireNonAlphanumeric = false;
            options.User.RequireUniqueEmail = true;
            LoginSecurityExtensions.ConfigureLoginLockout(options);
        })
        .AddRoles<IdentityRole>()
        .AddSignInManager()
        .AddEntityFrameworkStores<AppDbContext>();
}
