using System.ComponentModel.DataAnnotations;

namespace crudEbancoDist8.Models
{
    public class Bebidas
    {

        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;

        [StringLength(1000)]
        public string? Description { get; set; }
        public decimal Price { get; set; } = 0;

        public int Quantity { get; set; } = 0;

        public int CategoryId { get; set; }

        public Categoria Category { get; set; } = null!;

        public string? ImageUrl { get; set; }

        public string? ImagePublicId { get; set; }

        [System.Text.Json.Serialization.JsonIgnore]
        public byte[] RowVersion { get; private set; } = [];
    }
}
