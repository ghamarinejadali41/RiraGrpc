using Microsoft.EntityFrameworkCore;

namespace Rira.Api.Data;

public class PersonDbContext(DbContextOptions<PersonDbContext> options) : DbContext(options)
{
    public DbSet<Person> Persons => Set<Person>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var person = modelBuilder.Entity<Person>();
        person.Property(p => p.FirstName).HasMaxLength(100).IsRequired();
        person.Property(p => p.LastName).HasMaxLength(100).IsRequired();
        person.Property(p => p.NationalCode).HasMaxLength(10).IsRequired();
        person.HasIndex(p => p.NationalCode).IsUnique();
    }
}
