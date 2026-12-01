using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Configurations;

public class HostSecurityAgentConfiguration : IEntityTypeConfiguration<HostSecurityAgent>
{
    public void Configure(EntityTypeBuilder<HostSecurityAgent> builder)
    {
        builder.ToTable("host_security_agents");
        builder.HasKey(a => a.Id);
        builder.Property(a => a.Provider).HasMaxLength(HostSecurityAgent.MaxProviderLength).IsRequired();
        builder.Property(a => a.Status).HasConversion<string>().HasMaxLength(16).IsRequired();
        builder.Property(a => a.StatusReason).HasMaxLength(32);
        builder.Property(a => a.Version).HasMaxLength(HostSecurityAgent.MaxVersionLength);
        builder.Property(a => a.DeviceId).HasMaxLength(HostSecurityAgent.MaxDeviceIdLength);
        builder.Property(a => a.DetailJson).HasMaxLength(HostSecurityAgent.MaxDetailLength);
        builder.HasIndex(a => new { a.HostId, a.Provider }).IsUnique();
        builder.HasOne<Host>().WithMany().HasForeignKey(a => a.HostId).OnDelete(DeleteBehavior.Cascade);
    }
}

public class HostSecurityAgentDeviceIdConfiguration : IEntityTypeConfiguration<HostSecurityAgentDeviceId>
{
    public void Configure(EntityTypeBuilder<HostSecurityAgentDeviceId> builder)
    {
        builder.ToTable("host_security_agent_device_ids");
        builder.HasKey(a => a.Id);
        builder.Property(a => a.Provider).HasMaxLength(HostSecurityAgent.MaxProviderLength).IsRequired();
        builder.Property(a => a.DeviceId).HasMaxLength(HostSecurityAgent.MaxDeviceIdLength).IsRequired();
        builder.HasIndex(a => new { a.HostId, a.Provider, a.DeviceId }).IsUnique();
        builder.HasOne<Host>().WithMany().HasForeignKey(a => a.HostId).OnDelete(DeleteBehavior.Cascade);
    }
}
