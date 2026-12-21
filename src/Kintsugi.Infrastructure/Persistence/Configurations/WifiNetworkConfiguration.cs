using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Configurations;

public class WifiNetworkConfiguration : IEntityTypeConfiguration<WifiNetwork>
{
    public void Configure(EntityTypeBuilder<WifiNetwork> builder)
    {
        builder.ToTable("wifi_networks");
        builder.HasKey(n => n.Id);
        // 32 bytes of UTF-8 is at most 32 characters.
        builder.Property(n => n.Ssid).HasMaxLength(32).IsRequired();
        builder.Property(n => n.Security).HasConversion<string>().HasMaxLength(32).IsRequired();
        // Plaintext on purpose (ScriptSecret's reasoning); write-only on the admin API. See WifiNetwork.
        builder.Property(n => n.Passphrase).HasMaxLength(WifiNetwork.MaxPassphraseLength).IsRequired();
        builder.Property(n => n.AssignedHostIds);
        builder.Property(n => n.Replaces);
        builder.Property(n => n.Signature).HasMaxLength(256);
        builder.Property(n => n.CreatedBy).HasMaxLength(255);
        builder.Property(n => n.UpdatedBy).HasMaxLength(255);
        // The unique index is on lower(ssid), which EF's fluent API cannot express: it is created in the AddWifiNetworks
        // migration with SQL, and WifiNetworkRepository.FindBySsidAsync is what turns a clash into a 409 before it gets there.
    }
}

public class HostWifiStateConfiguration : IEntityTypeConfiguration<HostWifiState>
{
    public void Configure(EntityTypeBuilder<HostWifiState> builder)
    {
        builder.ToTable("host_wifi_states");
        builder.HasKey(s => new { s.HostId, s.WifiNetworkId });
        builder.Property(s => s.State).HasConversion<string>().HasMaxLength(16).IsRequired();
        builder.Property(s => s.Detail).HasMaxLength(HostWifiState.MaxDetailLength);
        builder.HasOne<Host>().WithMany().HasForeignKey(s => s.HostId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<WifiNetwork>().WithMany().HasForeignKey(s => s.WifiNetworkId).OnDelete(DeleteBehavior.Cascade);
    }
}
