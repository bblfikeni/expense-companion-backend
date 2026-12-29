using Companion.Data.Models;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Companion.Data;

/// <summary>
/// The single flat-schema DbContext for the shared PostgreSQL 17 database.
/// Every service points at the same schema; only <c>Companion.Api</c> applies
/// migrations, the workers only check for pending ones.
/// </summary>
public class CompanionDbContext
    : IdentityDbContext<
        Profile,
        Role,
        int,
        IdentityUserClaim<int>,
        IdentityUserRole<int>,
        IdentityUserLogin<int>,
        IdentityRoleClaim<int>,
        IdentityUserToken<int>>
{
    public CompanionDbContext(DbContextOptions<CompanionDbContext> options)
        : base(options)
    {
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        OcrBenchmarkModel.Configure(builder);

        // snake_case is applied at the options level via
        // DbContextOptionsBuilderExtensions.UseCompanionDatabase.

        builder.Entity<Profile>(profile =>
        {
            profile.ToTable("profiles");

            profile.Property(p => p.FullName).HasMaxLength(255);

            // PopiaConsentGiven / PopiaConsentDate are intentionally NOT configured
            // further. Both are non-nullable value types, so they are NOT NULL with
            // no database default: the absence of a consent decision must be a
            // programming error, not a silent false. There is deliberately no CHECK
            // constraint — see Profile.PopiaConsentGiven.

            profile.Property(p => p.IsAnonymized).HasDefaultValue(false);

            profile.Property(p => p.PublicId)
                .HasDefaultValueSql("gen_random_uuid()")
                .ValueGeneratedOnAdd();
            profile.HasIndex(p => p.PublicId).IsUnique();

            // Identity configures its own index names explicitly, and
            // EFCore.NamingConventions leaves explicit names alone — so these are
            // renamed by hand to keep every index in the schema snake_case.
            // Reconfiguring NormalizedEmail's existing index also makes it unique,
            // replacing Identity's non-unique default rather than adding a second index.
            profile.HasIndex(p => p.NormalizedEmail)
                .IsUnique()
                .HasDatabaseName("ix_profiles_normalized_email");
            profile.HasIndex(p => p.NormalizedUserName)
                .IsUnique()
                .HasDatabaseName("ix_profiles_normalized_user_name");
        });

        builder.Entity<Role>(role =>
        {
            role.ToTable("roles");

            role.HasIndex(r => r.NormalizedName)
                .IsUnique()
                .HasDatabaseName("ix_roles_normalized_name");
        });

        builder.Entity<IdentityUserClaim<int>>(entity => entity.ToTable("profile_claims"));
        builder.Entity<IdentityUserRole<int>>(entity => entity.ToTable("profile_roles"));
        builder.Entity<IdentityUserLogin<int>>(entity => entity.ToTable("profile_logins"));
        builder.Entity<IdentityUserToken<int>>(entity => entity.ToTable("profile_tokens"));
        builder.Entity<IdentityRoleClaim<int>>(entity => entity.ToTable("role_claims"));

        builder.Entity<OutboxMessage>(entity =>
        {
            entity.ToTable("outbox_messages");

            entity.Property(e => e.Type).HasColumnType("text");
            entity.Property(e => e.Payload).HasColumnType("jsonb");
            entity.Property(e => e.EventId).HasColumnName("event_id");
            entity.Property(e => e.CorrelationId).HasColumnName("correlation_id");
            entity.Property(e => e.CreatedAt).HasColumnName("created_at").HasColumnType("timestamp with time zone");
            entity.Property(e => e.PublishedAt).HasColumnName("published_at").HasColumnType("timestamp with time zone");
            entity.Property(e => e.Attempts).HasColumnName("attempts");

            entity.HasIndex(e => e.EventId).IsUnique();

            // Partial index on rows that have not been relayed yet.
            entity.HasIndex(e => e.PublishedAt)
                .HasFilter("published_at IS NULL AND failed_at IS NULL")
                .HasDatabaseName("ix_outbox_messages_unpublished");
        });

        builder.Entity<MessageLog>(entity =>
        {
            entity.ToTable("message_log");

            entity.Property(e => e.Type).HasColumnType("text");
            entity.Property(e => e.Channel).HasMaxLength(100);
            entity.Property(e => e.Recipient).HasMaxLength(255);
            entity.Property(e => e.Status).HasMaxLength(50);
            entity.Property(e => e.CreatedAt).HasColumnType("timestamp with time zone");
        });

        builder.Entity<AuditLog>(entity =>
        {
            entity.ToTable("audit_log");

            entity.Property(e => e.Actor).HasMaxLength(255);
            entity.Property(e => e.Target).HasMaxLength(255);
            entity.Property(e => e.Action).HasMaxLength(100);
            entity.Property(e => e.CreatedAt).HasColumnType("timestamp with time zone");
        });

        builder.Entity<OtpCode>(entity =>
        {
            entity.ToTable("otp_codes");

            entity.Property(e => e.Purpose)
                .HasConversion<string>()
                .HasColumnType("text");
            entity.Property(e => e.CodeHash).HasColumnType("bytea");
            entity.Property(e => e.ExpiresAt).HasColumnName("expires_at").HasColumnType("timestamp with time zone");
            entity.Property(e => e.ConsumedAt).HasColumnName("consumed_at").HasColumnType("timestamp with time zone");
            entity.Property(e => e.CreatedAt).HasColumnName("created_at").HasColumnType("timestamp with time zone");
            entity.Property(e => e.Attempts).HasColumnName("attempts");

            entity.HasIndex(e => new { e.ProfileId, e.Purpose })
                .HasDatabaseName("ix_otp_codes_profile_id_purpose");
        });

        builder.Entity<RefreshToken>(entity =>
        {
            entity.ToTable("refresh_tokens");

            entity.HasKey(e => e.Id);

            entity.Property(e => e.Token)
                .HasColumnType("varchar(256)")
                .HasMaxLength(256);

            entity.Property(e => e.CreatedAt).HasColumnName("created_at").HasColumnType("timestamp with time zone");
            entity.Property(e => e.ExpiresAt).HasColumnName("expires_at").HasColumnType("timestamp with time zone");

            entity.HasIndex(e => e.Token).IsUnique();
            entity.HasIndex(e => e.SessionId);
            entity.Property(e => e.SessionId).HasDefaultValueSql("gen_random_uuid()");

            entity.HasOne(e => e.Profile)
                .WithMany()
                .HasForeignKey(e => e.ProfileId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<ExpenseExtractionStatusEntry>(entity =>
        {
            entity.ToTable("expense_extraction_statuses");
            entity.HasKey(status => status.Code);
            entity.Property(status => status.Code).HasConversion<string>().HasColumnType("varchar(20)");
            entity.HasData(Enum.GetValues<ExpenseExtractionStatus>()
                .Select(code => new ExpenseExtractionStatusEntry { Code = code }));
        });

        builder.Entity<ExpenseExtraction>(entity =>
        {
            entity.ToTable("expense_extractions");

            entity.HasKey(e => e.Id);

            entity.Property(e => e.ExpenseId).HasColumnName("expense_id");

            entity.Property(e => e.ExpensePublicId)
                .HasColumnType("uuid")
                .HasDefaultValueSql("gen_random_uuid()");

            entity.Property(e => e.Status).HasConversion<string>().HasColumnType("varchar(20)");
            entity.HasOne<ExpenseExtractionStatusEntry>()
                .WithMany()
                .HasForeignKey(e => e.Status)
                .OnDelete(DeleteBehavior.Restrict);

            entity.Property(e => e.ImageSetHash).HasColumnType("varchar(64)");
            entity.Property(e => e.OcrEngine).HasMaxLength(50).HasDefaultValue(ExpenseExtraction.PrimaryEngine);

            entity.Property(e => e.OverallConfidence).HasColumnName("overall_confidence").HasColumnType("double precision");

            entity.Property(e => e.ReviewRequired).HasColumnName("review_required");

            entity.Property(e => e.RejectionReason).HasColumnType("varchar(50)");

            entity.Property(e => e.Vendor).HasColumnType("varchar(255)");
            entity.Property(e => e.InvoiceReference).HasColumnType("varchar(255)");
            entity.Property(e => e.SuggestedDocumentType).HasColumnType("varchar(20)");

            entity.Property(e => e.ExpenseDate).HasColumnName("expense_date").HasColumnType("varchar(50)");

            entity.Property(e => e.TotalAmountCents).HasColumnName("total_amount_cents").HasColumnType("bigint");

            entity.Property(e => e.VatAmountCents).HasColumnName("vat_amount_cents").HasColumnType("bigint");

            entity.Property(e => e.VatClassification).HasColumnType("varchar(30)");

            entity.Property(e => e.IsValidTaxInvoice).HasColumnName("is_valid_tax_invoice");

            entity.Property(e => e.StartedAt).HasColumnName("started_at").HasColumnType("timestamp with time zone");

            entity.Property(e => e.CompletedAt).HasColumnName("completed_at").HasColumnType("timestamp with time zone");

            entity.Property(e => e.AttemptCount).HasColumnName("attempt_count");

            entity.Property(e => e.NextAttemptAt).HasColumnName("next_attempt_at").HasColumnType("timestamp with time zone");

            // Indexes
            entity.HasIndex(e => new { e.ExpensePublicId, e.OcrEngine, e.ImageSetHash }).IsUnique();

            entity.HasIndex(e => new { e.ExpenseId, e.Status });

            entity.HasIndex(e => new { e.ExpenseId, e.ImageSetHash, e.OcrEngine }).IsUnique();

            });

        builder.Entity<ExpenseImageResult>(entity =>
        {
            entity.ToTable("expense_image_results");

            entity.HasKey(e => e.Id);

            entity.Property(e => e.ExtractionId).HasColumnName("extraction_id");

            entity.Property(e => e.PageNo).HasColumnName("page_no");

            entity.Property(e => e.DocumentType).HasColumnType("varchar(50)");

            entity.Property(e => e.OcrEngine).HasColumnType("varchar(50)");

            entity.Property(e => e.ImageQualityScore).HasColumnName("image_quality_score").HasColumnType("double precision");

            entity.Property(e => e.OcrMeanConfidence).HasColumnName("ocr_mean_confidence").HasColumnType("double precision");

            entity.Property(e => e.ProofAmountCents).HasColumnName("proof_amount_cents").HasColumnType("bigint");

            entity.Property(e => e.ProofDate).HasColumnName("proof_date").HasColumnType("varchar(50)");

            entity.Property(e => e.FailureReason).HasColumnType("varchar(100)");

            // Indexes
            entity.HasIndex(e => new { e.ExtractionId, e.PageNo });

            // Foreign key to expense_extractions
            entity.HasOne(e => e.Extraction)
                .WithMany()
                .HasForeignKey(e => e.ExtractionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<Workspace>(entity =>
        {
            entity.ToTable("workspaces");
            entity.Property(e => e.PublicId).HasDefaultValueSql("gen_random_uuid()");
            entity.Property(e => e.Name).HasMaxLength(255);
            entity.HasIndex(e => e.PublicId).IsUnique();
            entity.HasOne(e => e.BillingProfile).WithMany().HasForeignKey(e => e.BillingProfileId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<WorkspaceMembership>(entity =>
        {
            entity.ToTable("workspace_memberships");
            entity.HasKey(e => new { e.WorkspaceId, e.ProfileId });
            entity.HasOne(e => e.Workspace).WithMany().HasForeignKey(e => e.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.Profile).WithMany().HasForeignKey(e => e.ProfileId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<Expense>(entity =>
        {
            entity.ToTable("expenses");
            entity.Property(e => e.PublicId).HasDefaultValueSql("gen_random_uuid()");
            entity.Property(e => e.Status).HasMaxLength(50);
            entity.Property(e => e.CaptureRequestId).HasColumnName("capture_request_id");
            entity.HasIndex(e => e.PublicId).IsUnique();
            entity.HasIndex(e => e.CaptureRequestId).IsUnique();
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.DraftLastActivityAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.HasIndex(e => new { e.WorkspaceId, e.CreatedAt, e.Id });
            entity.HasIndex(e => new { e.DraftLastActivityAt, e.Id })
                .HasFilter("status IN ('None', 'Uploaded')");
            entity.HasOne(e => e.Workspace).WithMany().HasForeignKey(e => e.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<ExpenseImage>(entity =>
        {
            entity.ToTable("expense_images", table =>
            {
                table.HasCheckConstraint("ck_expense_images_page_no", "page_no BETWEEN 1 AND 10");
                table.HasCheckConstraint("ck_expense_images_size", "size_bytes BETWEEN 1 AND 5242880");
                table.HasCheckConstraint("ck_expense_images_sha256", "sha256 ~ '^[0-9a-f]{64}$'");
                table.HasCheckConstraint("ck_expense_images_dimensions", "width > 0 AND height > 0");
                table.HasCheckConstraint("ck_expense_images_label", "label IS NULL OR label IN ('Receipt', 'ProofOfPayment')");
            });
            entity.Property(e => e.PublicId).HasDefaultValueSql("gen_random_uuid()");
            entity.Property(e => e.ContentType).HasMaxLength(100);
            entity.Property(e => e.Sha256).HasMaxLength(64);
            entity.Property(e => e.Label).HasMaxLength(255);
            entity.HasIndex(e => e.PublicId).IsUnique();
            entity.HasIndex(e => new { e.ExpenseId, e.Sha256 }).IsUnique();
            entity.HasOne(e => e.Expense).WithMany().HasForeignKey(e => e.ExpenseId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.UploadedByProfile).WithMany().HasForeignKey(e => e.UploadedByProfileId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<ExpenseImageBlob>(entity =>
        {
            entity.ToTable("expense_image_blobs", table => table.HasCheckConstraint("ck_expense_image_blobs_size", "octet_length(data) BETWEEN 1 AND 5242880"));
            entity.HasKey(e => e.ExpenseImageId);
            entity.Property(e => e.Content).HasColumnName("data");
            entity.HasOne(e => e.Image).WithOne(e => e.Blob).HasForeignKey<ExpenseImageBlob>(e => e.ExpenseImageId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<ExpensePdf>(entity =>
        {
            entity.ToTable("expense_pdfs", table =>
            {
                table.HasCheckConstraint("ck_expense_pdfs_page_count", $"page_count BETWEEN 1 AND {ExpensePdf.MaximumPages}");
                table.HasCheckConstraint("ck_expense_pdfs_size", $"size_bytes BETWEEN 1 AND {ExpensePdf.MaximumBytes} AND size_bytes = octet_length(data)");
                table.HasCheckConstraint("ck_expense_pdfs_sha256", "sha256 ~ '^[0-9a-f]{64}$'");
            });
            entity.HasKey(e => e.ExpenseId);
            entity.Property(e => e.ExpenseId).ValueGeneratedNever();
            entity.Property(e => e.Sha256).HasMaxLength(64);
            entity.Property(e => e.Content).HasColumnName("data");
            entity.HasIndex(e => e.PublicId).IsUnique();
            entity.HasOne(e => e.Expense).WithOne().HasForeignKey<ExpensePdf>(e => e.ExpenseId).OnDelete(DeleteBehavior.Cascade);
        });

        SeedPlatformAdmin(builder);

        builder.Entity<BillingCheckout>(entity =>
        {
            entity.ToTable("billing_checkouts");
            entity.HasIndex(checkout => new { checkout.ProfileId, checkout.Sandbox });
            entity.HasIndex(checkout => new { checkout.Sandbox, checkout.SubscriptionDigest }).IsUnique();
            entity.HasOne(checkout => checkout.Profile).WithMany().HasForeignKey(checkout => checkout.ProfileId);
        });
        builder.Entity<BillingPayment>(entity =>
        {
            entity.ToTable("billing_payments");
            entity.HasKey(payment => new { payment.Sandbox, payment.ProviderPaymentId });
            entity.HasOne(payment => payment.Checkout).WithMany().HasForeignKey(payment => payment.CheckoutId);
        });
    }

    /// <summary>
    /// Seeds the platform-admin role and its single <c>platform:*</c> permission
    /// claim through the migration, so every environment converges on the same
    /// RBAC baseline. Deliberately seeds no users.
    /// </summary>
    private static void SeedPlatformAdmin(ModelBuilder builder)
    {
        builder.Entity<Role>().HasData(
            new Role
            {
                Id = PlatformAdminRoleId,
                Name = Role.PlatformAdmin,
                NormalizedName = Role.PlatformAdmin.ToUpperInvariant(),

                // Pinned so the seed is fully deterministic in the migration rather
                // than relying on EF's generated value for this token.
                ConcurrencyStamp = PlatformAdminConcurrencyStamp,
            });

        builder.Entity<IdentityRoleClaim<int>>().HasData(
            new IdentityRoleClaim<int>
            {
                Id = PlatformAdminPermissionClaimId,
                RoleId = PlatformAdminRoleId,
                ClaimType = Role.PermissionClaimType,
                ClaimValue = Role.PlatformPermission,
            });
    }

    // Explicit ids keep the seed deterministic so the migration is idempotent and
    // the FK between role_claims and roles is stable across environments.
    private const int PlatformAdminRoleId = 1;

    private const int PlatformAdminPermissionClaimId = 1;

    private const string PlatformAdminConcurrencyStamp = "00000000-0000-0000-0000-000000000001";

    public DbSet<OtpCode> OtpCodes => Set<OtpCode>();

    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<BillingCheckout> BillingCheckouts => Set<BillingCheckout>();
    public DbSet<BillingPayment> BillingPayments => Set<BillingPayment>();

    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    public DbSet<ExpenseExtraction> ExpenseExtractions => Set<ExpenseExtraction>();

    public DbSet<ExpenseImageResult> ExpenseImageResults => Set<ExpenseImageResult>();

    public DbSet<Workspace> Workspaces => Set<Workspace>();
    public DbSet<WorkspaceMembership> WorkspaceMemberships => Set<WorkspaceMembership>();
    public DbSet<Expense> Expenses => Set<Expense>();
    public DbSet<ExpenseImage> ExpenseImages => Set<ExpenseImage>();
    public DbSet<ExpenseImageBlob> ExpenseImageBlobs => Set<ExpenseImageBlob>();
    public DbSet<ExpensePdf> ExpensePdfs => Set<ExpensePdf>();

    public DbSet<MessageLog> MessageLogs => Set<MessageLog>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();

    public DbSet<Profile> Profiles => Set<Profile>();
}
