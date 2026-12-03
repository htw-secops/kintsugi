using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Configurations;

public class RestartPolicySettingsConfiguration : IEntityTypeConfiguration<RestartPolicySettings>
{
    public void Configure(EntityTypeBuilder<RestartPolicySettings> builder)
    {
        builder.ToTable("restart_policy_settings");
        builder.HasKey(s => s.Id);
        builder.Property(s => s.QuietHours).HasMaxLength(11).IsRequired();
        builder.Property(s => s.SnoozeOptions).HasMaxLength(32).IsRequired();
        builder.Property(s => s.Rollout).HasConversion<string>().HasMaxLength(16).IsRequired();
        // The read-only list built from SnoozeOptions is not a column.
        builder.Ignore(s => s.SnoozeOptionList);
    }
}

public class RestartDepartmentRuleConfiguration : IEntityTypeConfiguration<RestartDepartmentRule>
{
    public void Configure(EntityTypeBuilder<RestartDepartmentRule> builder)
    {
        builder.ToTable("restart_department_rules");
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Department).HasMaxLength(RestartDepartmentRule.MaxDepartmentLength).IsRequired();
        builder.Property(r => r.Treatment).HasConversion<string>().HasMaxLength(32).IsRequired();
        // Unique as typed. The "one rule per department, ignoring case and spaces" rule is the validator's; the resolver compares
        // the same way when it looks a host's department up.
        builder.HasIndex(r => r.Department).IsUnique();
    }
}
