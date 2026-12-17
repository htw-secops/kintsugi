using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Configurations;

public class LapsSettingsConfiguration : IEntityTypeConfiguration<LapsSettings>
{
    public void Configure(EntityTypeBuilder<LapsSettings> builder)
    {
        builder.ToTable("laps_settings");
        builder.HasKey(s => s.Id);
        // An ordinal on the wire, a name in the table: a reordered enum must not silently change what is stored.
        builder.Property(s => s.Mode).HasConversion<string>().HasMaxLength(16).IsRequired();
        builder.Property(s => s.AccountName).HasMaxLength(20).IsRequired();
        builder.Property(s => s.KmsKeyVersion).HasMaxLength(LapsSettings.MaxKmsKeyVersionLength).IsRequired();
        builder.Property(s => s.PublicKeyPem).HasMaxLength(LapsSettings.MaxPublicKeyPemLength).IsRequired();
        builder.Property(s => s.KeyAlgorithm).HasMaxLength(64).IsRequired();
        builder.Property(s => s.PolicySignature).HasMaxLength(512).IsRequired();
        builder.Property(s => s.UpdatedBy).HasMaxLength(LapsSettings.MaxUpdatedByLength);
    }
}

public class HostLocalAdminConfiguration : IEntityTypeConfiguration<HostLocalAdmin>
{
    public void Configure(EntityTypeBuilder<HostLocalAdmin> builder)
    {
        builder.ToTable("host_local_admins");
        builder.HasKey(h => h.Id);
        builder.Property(h => h.State).HasMaxLength(HostLocalAdmin.MaxTokenLength).IsRequired();
        builder.Property(h => h.Account).HasMaxLength(HostLocalAdmin.MaxAccountLength).IsRequired();
        builder.Property(h => h.Proof).HasMaxLength(HostLocalAdmin.MaxTokenLength).IsRequired();
        builder.Property(h => h.ConsolePath).HasMaxLength(HostLocalAdmin.MaxTokenLength).IsRequired();
        builder.Property(h => h.LastError).HasMaxLength(HostLocalAdmin.MaxErrorLength);
        builder.HasIndex(h => h.HostId).IsUnique();
        builder.HasOne<Host>().WithMany().HasForeignKey(h => h.HostId).OnDelete(DeleteBehavior.Cascade);
    }
}

public class LocalAdminPasswordConfiguration : IEntityTypeConfiguration<LocalAdminPassword>
{
    public void Configure(EntityTypeBuilder<LocalAdminPassword> builder)
    {
        builder.ToTable("local_admin_passwords");
        builder.HasKey(p => p.Id);
        builder.Property(p => p.AccountName).HasMaxLength(HostLocalAdmin.MaxAccountLength).IsRequired();
        builder.Property(p => p.KeyVersion).HasMaxLength(LapsSettings.MaxKmsKeyVersionLength).IsRequired();
        builder.Property(p => p.Ciphertext).HasMaxLength(LocalAdminPassword.MaxCiphertextLength).IsRequired();
        builder.Property(p => p.Status).HasConversion<string>().HasMaxLength(16).IsRequired();
        builder.Property(p => p.SerialNumber).HasMaxLength(LocalAdminPassword.MaxSerialNumberLength).IsRequired();
        builder.Property(p => p.Hostname).HasMaxLength(LocalAdminPassword.MaxHostnameLength).IsRequired();
        // A retry of one escrow is one row. By serial, which is how an agent's rows are found.
        builder.HasIndex(p => new { p.SerialNumber, p.GenerationId }).IsUnique();
        builder.HasIndex(p => p.HostId);
        // Like BitLocker's keys, a removed host's passwords stay (a laptop that comes back is relinked by serial, and the
        // retention is 12 months from HostRemovedUtc): the host row's delete only clears the link.
        builder.HasOne<Host>().WithMany().HasForeignKey(p => p.HostId).OnDelete(DeleteBehavior.SetNull);
    }
}

public class LocalAdminPasswordRevealConfiguration : IEntityTypeConfiguration<LocalAdminPasswordReveal>
{
    public void Configure(EntityTypeBuilder<LocalAdminPasswordReveal> builder)
    {
        builder.ToTable("local_admin_password_reveals");
        builder.HasKey(r => r.Id);
        builder.Property(r => r.SerialNumber).HasMaxLength(LocalAdminPassword.MaxSerialNumberLength).IsRequired();
        builder.Property(r => r.Hostname).HasMaxLength(LocalAdminPassword.MaxHostnameLength).IsRequired();
        builder.Property(r => r.AccountName).HasMaxLength(HostLocalAdmin.MaxAccountLength).IsRequired();
        builder.Property(r => r.Status).HasConversion<string>().HasMaxLength(16).IsRequired();
        builder.Property(r => r.RevealedBy).HasMaxLength(LocalAdminPasswordReveal.MaxActorLength).IsRequired();
        builder.Property(r => r.Reason).HasMaxLength(LocalAdminPasswordReveal.MaxReasonLength).IsRequired();
        builder.HasIndex(r => r.PasswordId);
        builder.HasIndex(r => r.RevealedUtc);
        // No foreign keys on purpose: this is the record that outlives both the host and the escrow row, and nothing deletes from it.
    }
}
