using Microsoft.EntityFrameworkCore;

namespace Moltaro.Work.Samples.EfCore;

// The DbContext of the application, over the table sample_order that Program.cs creates before 02.
internal sealed class ShopContext(DbContextOptions<ShopContext> options) : DbContext(options)
{
    public DbSet<Order> Orders => Set<Order>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Order>(order =>
        {
            order.ToTable("sample_order");
            order.Property(row => row.Id).HasColumnName("id");
            order.Property(row => row.Customer).HasColumnName("customer");
            order.Property(row => row.Amount).HasColumnName("amount");
        });
    }
}
