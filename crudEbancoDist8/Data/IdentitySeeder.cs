using crudEbancoDist8.Authorization;
using crudEbancoDist8.Models;
using Microsoft.AspNetCore.Identity;

namespace crudEbancoDist.Data
{
    public static class IdentitySeeder
    {
        private static readonly string[] RequiredRoles = [AppRoles.Admin, AppRoles.User];

        internal static async Task<bool> RequiredRolesExistAsync(RoleManager<IdentityRole> roleManager)
        {
            foreach (var role in RequiredRoles)
            {
                if (!await roleManager.RoleExistsAsync(role))
                    return false;
            }

            return true;
        }

        public static async Task SeedRolesAsync(
            RoleManager<IdentityRole> roleManager)
        {
            foreach (var role in RequiredRoles)
            {
                var roleExists =
                    await roleManager.RoleExistsAsync(role);

                if (!roleExists)
                {
                    var result = await roleManager.CreateAsync(
                        new IdentityRole(role));
                    if (!result.Succeeded && !await roleManager.RoleExistsAsync(role))
                    {
                        throw new InvalidOperationException(
                            "Não foi possível inicializar as roles obrigatórias.");
                    }
                }
            }
        }

        public static async Task SeedAdminAsync(
            UserManager<Usuario> userManager,
                string userId)
        {
            var usuario = await userManager.FindByIdAsync(userId);

            if (usuario is null)
            {
                throw new InvalidOperationException(
                    "Usuário configurado para administrador não encontrado.");
            }

            var jaEhAdmin = await userManager.IsInRoleAsync(
                usuario,
                AppRoles.Admin);

            if (jaEhAdmin)
            {
                return;
            }

            var result = await userManager.AddToRoleAsync(
                usuario,
                AppRoles.Admin);

            if (!result.Succeeded)
            {
                var errors = string.Join(
                    "; ",
                    result.Errors.Select(error => error.Description));

                throw new InvalidOperationException(
                    $"Erro ao atribuir Admin: {errors}");
            }
        }


    }
}
