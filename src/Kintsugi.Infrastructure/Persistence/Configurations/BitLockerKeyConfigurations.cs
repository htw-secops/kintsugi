using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Configurations;

public class BitLockerRecoveryKeyConfiguration : IEntityTypeConfiguration<BitLockerRecoveryKey>
{
    public void Configure(EntityTypeBuilder<BitLockerRecoveryKey> builder)
    {
        builder.ToTable("bitlocker_recovery_keys");
        builder.HasKey(k => k.Id);
        builder.Ignore(k => k.IsCurrent);
        builder.Ignore(k => k.RotationPending);
        builder.Property(k => k.SerialNumber).HasMaxLength(BitLockerRecoveryKey.MaxSerialNumberLength).IsRequired();
        builder.Property(k => k.Hostname).HasMaxLength(BitLockerRecoveryKey.MaxHostnameLength).IsRequired();
        builder.Property(k => k.MountPoint).HasMaxLength(8).IsRequired();
        builder.Property(k => k.ProtectorId).HasMaxLength(BitLockerRecoveryKey.ProtectorIdLength).IsRequired();
        // The Data Protection payload, base64url: a few hundred characters, so no limit to outgrow.
        builder.Property(k => k.ProtectedPassword).IsRequired();
        builder.Property(k => k.LastRevealedBy).HasMaxLength(BitLockerRecoveryKey.MaxActorLength);
        // One row per protector per machine; a report finds its rows by serial number.
        builder.HasIndex(k => new { k.SerialNumber, k.ProtectorId }).IsUnique();
        builder.HasIndex(k => k.HostId);
        // Unlike every other per-host table, a removed host's keys stay (the owner's decision, IP-1157): the host row's delete only
        // clears the link, and the copied serial number and hostname keep the key findable.
        builder.HasOne<Host>().WithMany().HasForeignKey(k => k.HostId).OnDelete(DeleteBehavior.SetNull);
    }
}

public class BitLockerKeyRevealConfiguration : IEntityTypeConfiguration<BitLockerKeyReveal>
{
    public void Configure(EntityTypeBuilder<BitLockerKeyReveal> builder)
    {
        builder.ToTable("bitlocker_key_reveals");
        builder.HasKey(r => r.Id);
        builder.Property(r => r.SerialNumber).HasMaxLength(BitLockerRecoveryKey.MaxSerialNumberLength).IsRequired();
        builder.Property(r => r.Hostname).HasMaxLength(BitLockerRecoveryKey.MaxHostnameLength).IsRequired();
        builder.Property(r => r.ProtectorId).HasMaxLength(BitLockerRecoveryKey.ProtectorIdLength).IsRequired();
        builder.Property(r => r.RevealedBy).HasMaxLength(BitLockerRecoveryKey.MaxActorLength).IsRequired();
        builder.Property(r => r.Reason).HasMaxLength(BitLockerKeyReveal.MaxReasonLength).IsRequired();
        builder.HasIndex(r => r.KeyId);
        builder.HasIndex(r => r.RevealedUtc);
        // No foreign keys on purpose: this is the record that outlives both the host and the key row.
    }
}
