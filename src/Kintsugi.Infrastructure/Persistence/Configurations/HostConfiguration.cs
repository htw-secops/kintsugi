using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Configurations;

public class HostConfiguration : IEntityTypeConfiguration<Host>
{
    public void Configure(EntityTypeBuilder<Host> builder)
    {
        builder.ToTable("hosts");

        builder.HasKey(h => h.Id);

        builder.Property(h => h.Hostname).HasMaxLength(255).IsRequired();
        builder.Property(h => h.SerialNumber).HasMaxLength(128).IsRequired();
        builder.Property(h => h.OperatingSystem).HasMaxLength(255);
        builder.Property(h => h.IpAddress).HasMaxLength(45);
        builder.Property(h => h.PublicIpAddress).HasMaxLength(45);
        builder.Property(h => h.Status).HasConversion<string>().HasMaxLength(32);
        // IP-1218: by name, nullable. Null overrides mean "use the fleet's"; a null status means no report has arrived.
        builder.Property(h => h.LocationStatus).HasConversion<string>().HasMaxLength(32);
        builder.Property(h => h.LocationStatusDetail).HasMaxLength(Host.MaxLocationStatusDetailLength);
        // By name, like Status, so a role can be added without renumbering. The AddHostRole migration fills the rows already
        // there with EndUserDevice: every host is one until its agent says otherwise (IP-1128).
        builder.Property(h => h.Role).HasConversion<string>().HasMaxLength(32);
        // IP-1130. By name too, and a new column defaults every existing row to Manual: nothing patches until somebody says.
        builder.Property(h => h.PatchMode).HasConversion<string>().HasMaxLength(32);
        builder.Property(h => h.PatchWindowDay).HasConversion<string>().HasMaxLength(16);
        builder.Property(h => h.PatchWindowTimeZone).HasMaxLength(ServerPatchWindow.MaxTimeZoneLength);
        // Worked out from the columns above, never stored.
        builder.Ignore(h => h.PatchWindow);
        builder.Ignore(h => h.PatchRunPending);
        builder.Property(h => h.OperatingSystemLatestVersion).HasMaxLength(64);
        builder.Property(h => h.RestartRequiredBecause).HasMaxLength(Host.MaxRestartBecauseLength);
        builder.Property(h => h.RunningKernel).HasMaxLength(Host.MaxRunningKernelLength);
        builder.Property(h => h.AgentVersion).HasMaxLength(64);
        builder.Property(h => h.MaintenanceReason).HasMaxLength(Host.MaxMaintenanceReasonLength);
        builder.Property(h => h.LastLoggedInUser).HasMaxLength(Host.MaxLastLoggedInUserLength);
        builder.Property(h => h.DiskEncryption).HasMaxLength(20);
        builder.Property(h => h.DiskEncryptionReadUtc);
        builder.Property(h => h.WindowsUpdateStateJson).HasMaxLength(Host.MaxWindowsUpdateStateLength);
        // text, not varchar: the checked inventory is bounded by construction (HardwareInventory's caps), and the entity's
        // own MaxHardwareInventoryLength is the guard.
        builder.Property(h => h.HardwareInventoryJson).HasColumnType("text");
        // os-release ID, and os-release VERSION_ID / the Windows build-with-revision. Both are
        // short machine-readable tokens rather than the prose OperatingSystem carries.
        builder.Property(h => h.OperatingSystemId).HasMaxLength(64);
        builder.Property(h => h.OperatingSystemVersionId).HasMaxLength(64);

        builder.Property(h => h.Organization).HasMaxLength(Host.MaxProfileTextLength);
        builder.Property(h => h.Department).HasMaxLength(Host.MaxProfileTextLength);
        builder.Property(h => h.Location).HasMaxLength(Host.MaxProfileTextLength);
        builder.Property(h => h.Model).HasMaxLength(Host.MaxModelLength);
        builder.Property(h => h.WarrantySource).HasMaxLength(32);
        builder.Property(h => h.AssignedName).HasMaxLength(Host.MaxAssignedNameLength);
        builder.Property(h => h.AssignedEmail).HasMaxLength(Host.MaxAssignedEmailLength);

        builder.HasIndex(h => h.Hostname).IsUnique();
        builder.HasIndex(h => h.SerialNumber).IsUnique();
    }
}
