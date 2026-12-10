using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Configurations;

public class PrinterConfiguration : IEntityTypeConfiguration<Printer>
{
    public void Configure(EntityTypeBuilder<Printer> builder)
    {
        builder.ToTable("printers");
        builder.HasKey(p => p.Id);
        builder.Property(p => p.Name).HasMaxLength(Printer.MaxNameLength).IsRequired();
        builder.Property(p => p.Address).HasMaxLength(Printer.MaxAddressLength).IsRequired();
        builder.Property(p => p.DriverName).HasMaxLength(Printer.MaxDriverNameLength).IsRequired();
        builder.Property(p => p.Duplex).HasConversion<string>().HasMaxLength(32).IsRequired();
        builder.Property(p => p.Paper).HasMaxLength(16).IsRequired();
        builder.Property(p => p.SecurePrint).HasConversion<string>().HasMaxLength(32).IsRequired();
        // text[] and uuid[], like SoftwareTitle's lists: nothing queries from the host side, and a removed host's id
        // just stops matching.
        builder.Property(p => p.Replaces);
        builder.Property(p => p.Networks);
        builder.Property(p => p.AssignedHostIds);
        builder.Property(p => p.Office).HasMaxLength(Printer.MaxOfficeLength);
        builder.Property(p => p.Signature).HasMaxLength(256);
        builder.Property(p => p.PrintDefaults).HasMaxLength(Printer.MaxPrintDefaultsLength);
        builder.Property(p => p.PrintDefaultsSignature).HasMaxLength(256);
        builder.Property(p => p.CreatedBy).HasMaxLength(255);
        builder.Property(p => p.UpdatedBy).HasMaxLength(255);
        builder.HasIndex(p => p.Name).IsUnique();
        // Restrict: DeletePrinterDriverPackageCommandHandler refuses a package in use, and this keeps the database saying
        // the same if anything else ever tries.
        builder.HasOne<PrinterDriverPackage>().WithMany().HasForeignKey(p => p.DriverPackageId).OnDelete(DeleteBehavior.Restrict);
    }
}

public class PrinterDriverPackageConfiguration : IEntityTypeConfiguration<PrinterDriverPackage>
{
    public void Configure(EntityTypeBuilder<PrinterDriverPackage> builder)
    {
        builder.ToTable("printer_driver_packages");
        builder.HasKey(p => p.Id);
        builder.Property(p => p.FileName).HasMaxLength(PrinterDriverPackage.MaxFileNameLength).IsRequired();
        builder.Property(p => p.Sha256).HasMaxLength(64).IsRequired();
        builder.Property(p => p.UploadedBy).HasMaxLength(255);
        builder.Ignore(p => p.StorageName);
        builder.HasIndex(p => p.Sha256).IsUnique();
    }
}

public class HostPrinterStateConfiguration : IEntityTypeConfiguration<HostPrinterState>
{
    public void Configure(EntityTypeBuilder<HostPrinterState> builder)
    {
        builder.ToTable("host_printer_states");
        builder.HasKey(s => s.Id);
        builder.Property(s => s.State).HasConversion<string>().HasMaxLength(16).IsRequired();
        builder.Property(s => s.Detail).HasMaxLength(HostPrinterState.MaxDetailLength);
        builder.HasIndex(s => new { s.HostId, s.PrinterId }).IsUnique();
        builder.HasOne<Host>().WithMany().HasForeignKey(s => s.HostId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<Printer>().WithMany().HasForeignKey(s => s.PrinterId).OnDelete(DeleteBehavior.Cascade);
    }
}

public class PrinterSettingsConfiguration : IEntityTypeConfiguration<PrinterSettings>
{
    public void Configure(EntityTypeBuilder<PrinterSettings> builder)
    {
        builder.ToTable("printer_settings");
        builder.HasKey(s => s.Id);
        // text[], like Printer.Networks.
        builder.Property(s => s.OfficePublicAddresses);
    }
}
