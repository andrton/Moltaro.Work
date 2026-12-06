using Microsoft.EntityFrameworkCore;
using Moltaro.Work.Samples.EfCore;

namespace Moltaro.Work.Samples.HandlerTransaction;

// The DbContext of the handler of customer totals, over the orders of 09 and the table sample_customer_total, which
// Program.cs creates before 02.
internal sealed class TotalsContext(DbContextOptions<TotalsContext> options) : DbContext(options)
{
    public DbSet<Order> Orders => Set<Order>();

    public DbSet<CustomerTotal> CustomerTotals => Set<CustomerTotal>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Order>(order =>
        {
            order.ToTable("sample_order");
            order.Property(row => row.Id).HasColumnName("id");
            order.Property(row => row.Customer).HasColumnName("customer");
            order.Property(row => row.Amount).HasColumnName("amount");
        });

        modelBuilder.Entity<CustomerTotal>(total =>
        {
            total.ToTable("sample_customer_total");
            total.HasKey(row => row.Customer);
            total.Property(row => row.Customer).HasColumnName("customer");
            total.Property(row => row.Total).HasColumnName("total");
        });
    }
}
