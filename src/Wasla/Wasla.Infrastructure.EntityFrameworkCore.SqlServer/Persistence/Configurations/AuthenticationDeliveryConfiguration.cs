using BuildingBlock.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Email;

namespace Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence.Configurations;

internal sealed class AuthenticationDeliveryConfiguration : IWriteEntityConfiguration<AuthenticationDeliveryMessage>
{
    public void ConfigureAggregate(EntityTypeBuilder<AuthenticationDeliveryMessage> builder)
    {
        builder.ToTable("AuthenticationDeliveries");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Destination).HasMaxLength(200).IsRequired();
        builder.Property(x => x.ClientKey).HasMaxLength(128).IsRequired();
        builder.Property(x => x.ProviderMessageId).HasMaxLength(128);
        builder.HasIndex(x => new { x.SourceId, x.Purpose, x.Channel }).IsUnique();
        builder.HasIndex(x => new { x.Channel, x.Destination, x.CreatedOnUtc });
        builder.HasIndex(x => new { x.AccountId, x.CreatedOnUtc });
        builder.HasIndex(x => new { x.ClientKey, x.CreatedOnUtc });
        builder.HasIndex(x => new { x.Status, x.DueOnUtc });
    }
}
