using Astra.Api.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace Astra.Api.Persistence;

public sealed class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    public DbSet<User> Users => Set<User>();
    public DbSet<Corpus> Corpora => Set<Corpus>();
    public DbSet<SourceVersion> SourceVersions => Set<SourceVersion>();
    public DbSet<SourceFile> SourceFiles => Set<SourceFile>();
    public DbSet<Subroutine> Subroutines => Set<Subroutine>();
    public DbSet<EvidenceChunk> EvidenceChunks => Set<EvidenceChunk>();
    public DbSet<FileFactsRow> FileFacts => Set<FileFactsRow>();
    public DbSet<ClaimSetRow> ClaimSets => Set<ClaimSetRow>();
    public DbSet<AppUser> AppUsers => Set<AppUser>();
    public DbSet<AppSession> AppSessions => Set<AppSession>();
    public DbSet<ApiToken> ApiTokens => Set<ApiToken>();
    public DbSet<GraphEntity> GraphEntities => Set<GraphEntity>();
    public DbSet<GraphLink> GraphLinks => Set<GraphLink>();
    public DbSet<Spec> Specs => Set<Spec>();
    public DbSet<LlmCall> LlmCalls => Set<LlmCall>();
    public DbSet<ClaimReview> ClaimReviews => Set<ClaimReview>();
    public DbSet<Signature> Signatures => Set<Signature>();
    public DbSet<SpecRevision> SpecRevisions => Set<SpecRevision>();
    public DbSet<SigningKey> SigningKeys => Set<SigningKey>();
    public DbSet<AuditEvent> AuditEvents => Set<AuditEvent>();
    public DbSet<Scaffold> Scaffolds => Set<Scaffold>();
    public DbSet<ValidationRun> ValidationRuns => Set<ValidationRun>();
    public DbSet<ModuleAssembly> ModuleAssemblies => Set<ModuleAssembly>();
    public DbSet<QualityDecision> QualityDecisions => Set<QualityDecision>();
    public DbSet<QualityTriageRow> QualityTriages => Set<QualityTriageRow>();
    public DbSet<Comment> Comments => Set<Comment>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<NotificationRead> NotificationReads => Set<NotificationRead>();
    public DbSet<SpecFollow> SpecFollows => Set<SpecFollow>();
    public DbSet<ProjectDecision> ProjectDecisions => Set<ProjectDecision>();
    public DbSet<WorkflowDeferral> WorkflowDeferrals => Set<WorkflowDeferral>();
    public DbSet<EquivalenceReview> EquivalenceReviews => Set<EquivalenceReview>();
    public DbSet<WorkflowOverrideGrant> WorkflowOverrideGrants => Set<WorkflowOverrideGrant>();
    public DbSet<ClosingReportRecord> ClosingReports => Set<ClosingReportRecord>();
    public DbSet<PlatformConfig> PlatformConfigs => Set<PlatformConfig>();
    public DbSet<GoldenDatasetEntry> GoldenDatasetEntries => Set<GoldenDatasetEntry>();
    public DbSet<GoldenDatasetRun> GoldenDatasetRuns => Set<GoldenDatasetRun>();
    public DbSet<HarmonisationRun> HarmonisationRuns => Set<HarmonisationRun>();
    public DbSet<HarmonisationFinding> HarmonisationFindings => Set<HarmonisationFinding>();
    public DbSet<MigrationPlan> MigrationPlans => Set<MigrationPlan>();
    public DbSet<MigrationWave> MigrationWaves => Set<MigrationWave>();
    public DbSet<WorkRun> WorkRuns => Set<WorkRun>();
    public DbSet<WorkItem> WorkItems => Set<WorkItem>();
    public DbSet<DocSection> DocSections => Set<DocSection>();
    public DbSet<DocGenerationRun> DocGenerationRuns => Set<DocGenerationRun>();
    public DbSet<PatternAnalysisRun> PatternAnalysisRuns => Set<PatternAnalysisRun>();
    public DbSet<PatternCluster> PatternClusters => Set<PatternCluster>();
    public DbSet<ArchetypeProposal> ArchetypeProposals => Set<ArchetypeProposal>();
    public DbSet<RoutineDigest> RoutineDigests => Set<RoutineDigest>();
    public DbSet<Conversation> Conversations => Set<Conversation>();
    public DbSet<ConversationMessage> ConversationMessages => Set<ConversationMessage>();

    // Every saved LlmCall is reported to the ambient work scope (per-item usage, per-run
    // cost ceiling) and the limiters' token window, wherever in the code base it is written.
    private void ReportLlmCalls()
    {
        foreach (var e in ChangeTracker.Entries<LlmCall>())
            if (e.State == EntityState.Added) Astra.Api.Llm.LlmUsage.Publish(e.Entity);
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        ReportLlmCalls();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        ReportLlmCalls();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<PlatformConfig>(b =>
        {
            b.ToTable("platform_configs");
            b.HasKey(x => x.Key);
            b.Property(x => x.Key).HasColumnName("key").HasMaxLength(64).IsRequired();
            b.Property(x => x.ValueJson).HasColumnName("value_json").HasColumnType("jsonb").IsRequired();
            b.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            b.Property(x => x.UpdatedBy).HasColumnName("updated_by");
            b.Property(x => x.UpdatedByDisplay).HasColumnName("updated_by_display").HasMaxLength(160);
        });

        modelBuilder.Entity<User>(b =>
        {
            b.ToTable("users");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.Email).HasColumnName("email").HasMaxLength(320).IsRequired();
            b.Property(x => x.DisplayName).HasColumnName("display_name").HasMaxLength(160).IsRequired();
            b.Property(x => x.Persona).HasColumnName("persona").HasMaxLength(32).IsRequired();
            b.Property(x => x.IdpSubject).HasColumnName("idp_subject").HasMaxLength(256).IsRequired();
            b.Property(x => x.CreatedAt).HasColumnName("created_at");
            b.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            b.HasIndex(x => x.Email).IsUnique();
        });

        modelBuilder.Entity<Corpus>(b =>
        {
            b.ToTable("corpora");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.Name).HasColumnName("name").HasMaxLength(200).IsRequired();
            b.Property(x => x.SourceType).HasColumnName("source_type").HasMaxLength(20).IsRequired();
            b.Property(x => x.SourceUrl).HasColumnName("source_url").HasMaxLength(2048);
            b.Property(x => x.Branch).HasColumnName("branch").HasMaxLength(255);
            b.Property(x => x.SourceRoot).HasColumnName("source_root").HasMaxLength(1024);
            b.Property(x => x.State).HasColumnName("state").HasMaxLength(32).IsRequired();
            b.Property(x => x.FileCount).HasColumnName("file_count");
            b.Property(x => x.TotalLoc).HasColumnName("total_loc");
            b.Property(x => x.OwnerId).HasColumnName("owner_id");
            b.Property(x => x.LatestVersionId).HasColumnName("latest_version_id");
            b.Property(x => x.SettingsJson).HasColumnName("settings_json").HasColumnType("jsonb");
            b.Property(x => x.CreatedAt).HasColumnName("created_at");
            b.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            b.HasIndex(x => x.Name).IsUnique();
        });

        modelBuilder.Entity<SourceVersion>(b =>
        {
            b.ToTable("source_versions");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.CorpusId).HasColumnName("corpus_id");
            b.Property(x => x.GitCommitHash).HasColumnName("git_commit_hash").HasMaxLength(64);
            b.Property(x => x.IngestedAt).HasColumnName("ingested_at");
            b.Property(x => x.IngestedBy).HasColumnName("ingested_by");
            b.Property(x => x.FileManifestBlobUri).HasColumnName("file_manifest_blob_uri").HasMaxLength(1024);
            b.HasOne(x => x.Corpus).WithMany(c => c.Versions)
             .HasForeignKey(x => x.CorpusId).OnDelete(DeleteBehavior.Cascade);
            b.HasIndex(x => new { x.CorpusId, x.IngestedAt });
        });

        modelBuilder.Entity<SourceFile>(b =>
        {
            b.ToTable("source_files");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.SourceVersionId).HasColumnName("source_version_id");
            b.Property(x => x.RelativePath).HasColumnName("relative_path").HasMaxLength(1024).IsRequired();
            b.Property(x => x.FileHash).HasColumnName("file_hash").HasMaxLength(80).IsRequired();
            b.Property(x => x.LineCount).HasColumnName("line_count");
            b.Property(x => x.BlobUri).HasColumnName("blob_uri").HasMaxLength(1024).IsRequired();
            b.Property(x => x.Kind).HasColumnName("kind").HasMaxLength(32).IsRequired().HasDefaultValue("code");
            b.Property(x => x.ContentType).HasColumnName("content_type").HasMaxLength(128);
            b.Property(x => x.SizeBytes).HasColumnName("size_bytes");
            b.Property(x => x.MetaJson).HasColumnName("meta_json").HasColumnType("jsonb");
            b.HasOne(x => x.SourceVersion).WithMany(v => v.Files)
             .HasForeignKey(x => x.SourceVersionId).OnDelete(DeleteBehavior.Cascade);
            b.HasIndex(x => new { x.SourceVersionId, x.RelativePath }).IsUnique();
        });

        modelBuilder.Entity<EvidenceChunk>(b =>
        {
            b.ToTable("evidence_chunks");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.ShortId).HasColumnName("short_id").HasMaxLength(40).IsRequired();
            b.Property(x => x.SourceVersionId).HasColumnName("source_version_id");
            b.Property(x => x.SourceFileId).HasColumnName("source_file_id");
            b.Property(x => x.Kind).HasColumnName("kind").HasMaxLength(32).IsRequired();
            b.Property(x => x.TrustTier).HasColumnName("trust_tier").HasMaxLength(16).IsRequired();
            b.Property(x => x.Locator).HasColumnName("locator").HasMaxLength(400).IsRequired();
            b.Property(x => x.Label).HasColumnName("label").HasMaxLength(300).IsRequired();
            b.Property(x => x.Text).HasColumnName("text");
            b.Property(x => x.StructuredJson).HasColumnName("structured_json").HasColumnType("jsonb");
            b.Property(x => x.TextHash).HasColumnName("text_hash").HasMaxLength(80).IsRequired();
            b.Property(x => x.LineStart).HasColumnName("line_start");
            b.Property(x => x.LineEnd).HasColumnName("line_end");
            b.Property(x => x.Ordinal).HasColumnName("ordinal");
            b.Property(x => x.CreatedAt).HasColumnName("created_at");
            b.HasOne<SourceVersion>().WithMany()
             .HasForeignKey(x => x.SourceVersionId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne(x => x.SourceFile).WithMany()
             .HasForeignKey(x => x.SourceFileId).OnDelete(DeleteBehavior.Cascade);
            b.HasIndex(x => new { x.SourceVersionId, x.ShortId }).IsUnique();
            b.HasIndex(x => new { x.SourceFileId, x.Locator }).IsUnique();
            b.HasIndex(x => new { x.SourceVersionId, x.Kind });
        });

        // What each artefact file states (tables, jobs …) and the entity graph merged from it.
        modelBuilder.Entity<FileFactsRow>(b =>
        {
            b.ToTable("file_facts");
            b.HasKey(x => x.SourceFileId);
            b.Property(x => x.SourceFileId).HasColumnName("source_file_id");
            b.Property(x => x.SourceVersionId).HasColumnName("source_version_id");
            b.Property(x => x.FactsJson).HasColumnName("facts_json").HasColumnType("jsonb").IsRequired();
            b.Property(x => x.BuiltAt).HasColumnName("built_at");
            b.HasOne(x => x.SourceFile).WithMany()
             .HasForeignKey(x => x.SourceFileId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne<SourceVersion>().WithMany()
             .HasForeignKey(x => x.SourceVersionId).OnDelete(DeleteBehavior.Cascade);
            b.HasIndex(x => x.SourceVersionId);
        });

        // WS7 K7 — the claims read from narrative evidence and what structured evidence says about them.
        modelBuilder.Entity<AppUser>(b =>
        {
            b.ToTable("app_users");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.Username).HasColumnName("username").HasMaxLength(64).IsRequired();
            b.HasIndex(x => x.Username).IsUnique();
            b.Property(x => x.DisplayName).HasColumnName("display_name").HasMaxLength(120).IsRequired();
            b.Property(x => x.Personas).HasColumnName("personas").HasMaxLength(64).IsRequired();
            b.Property(x => x.PasswordHash).HasColumnName("password_hash").HasMaxLength(256).IsRequired();
            b.Property(x => x.FailedAttempts).HasColumnName("failed_attempts");
            b.Property(x => x.LockedUntil).HasColumnName("locked_until");
            b.Property(x => x.CreatedAt).HasColumnName("created_at");
        });

        modelBuilder.Entity<ApiToken>(b =>
        {
            b.ToTable("api_tokens");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.Name).HasColumnName("name").HasMaxLength(100).IsRequired();
            b.Property(x => x.Prefix).HasColumnName("prefix").HasMaxLength(24).IsRequired();
            b.Property(x => x.TokenHash).HasColumnName("token_hash").HasMaxLength(64).IsRequired();
            b.HasIndex(x => x.TokenHash).IsUnique();
            b.Property(x => x.Personas).HasColumnName("personas").HasMaxLength(100).IsRequired();
            b.Property(x => x.CreatedByUserId).HasColumnName("created_by_user_id");
            b.Property(x => x.CreatedBy).HasColumnName("created_by").HasMaxLength(200).IsRequired();
            b.Property(x => x.CreatedAt).HasColumnName("created_at");
            b.Property(x => x.ExpiresAt).HasColumnName("expires_at");
            b.Property(x => x.LastUsedAt).HasColumnName("last_used_at");
            b.Property(x => x.RevokedAt).HasColumnName("revoked_at");
            b.Property(x => x.RevokedBy).HasColumnName("revoked_by").HasMaxLength(200);
        });

        modelBuilder.Entity<SpecRevision>(b =>
        {
            b.ToTable("spec_revisions");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.SpecId).HasColumnName("spec_id");
            b.Property(x => x.SubroutineId).HasColumnName("subroutine_id");
            b.Property(x => x.Revision).HasColumnName("revision");
            b.Property(x => x.SpecJson).HasColumnName("spec_json").HasColumnType("jsonb").IsRequired();
            b.Property(x => x.SpecState).HasColumnName("spec_state").HasMaxLength(32).IsRequired();
            b.Property(x => x.SignatureJson).HasColumnName("signature_json");
            b.Property(x => x.ClaimReviewsJson).HasColumnName("claim_reviews_json").IsRequired();
            b.Property(x => x.Reason).HasColumnName("reason").IsRequired();
            b.Property(x => x.RevisedBy).HasColumnName("revised_by").HasMaxLength(200).IsRequired();
            b.Property(x => x.RevisedAt).HasColumnName("revised_at");
            b.HasIndex(x => new { x.SpecId, x.Revision }).IsUnique();
        });

        modelBuilder.Entity<AppSession>(b =>
        {
            b.ToTable("app_sessions");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.UserId).HasColumnName("user_id");
            b.Property(x => x.TokenHash).HasColumnName("token_hash").HasMaxLength(64).IsRequired();
            b.HasIndex(x => x.TokenHash).IsUnique();
            b.Property(x => x.CreatedAt).HasColumnName("created_at");
            b.Property(x => x.ExpiresAt).HasColumnName("expires_at");
            b.HasOne<AppUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ClaimSetRow>(b =>
        {
            b.ToTable("claim_sets");
            b.HasKey(x => x.SourceVersionId);
            b.Property(x => x.SourceVersionId).HasColumnName("source_version_id");
            b.Property(x => x.Json).HasColumnName("json").HasColumnType("jsonb").IsRequired();
            b.Property(x => x.ModelCalls).HasColumnName("model_calls");
            b.Property(x => x.ElapsedMs).HasColumnName("elapsed_ms");
            b.Property(x => x.BuiltAt).HasColumnName("built_at");
            b.HasOne<SourceVersion>().WithMany()
             .HasForeignKey(x => x.SourceVersionId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<GraphEntity>(b =>
        {
            b.ToTable("graph_entities");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.SourceVersionId).HasColumnName("source_version_id");
            b.Property(x => x.Type).HasColumnName("type").HasMaxLength(32).IsRequired();
            b.Property(x => x.Key).HasColumnName("key").IsRequired();
            b.Property(x => x.Name).HasColumnName("name").IsRequired();
            b.Property(x => x.Declared).HasColumnName("declared");
            b.Property(x => x.AttrsJson).HasColumnName("attrs_json").HasColumnType("jsonb");
            b.Property(x => x.EvidenceJson).HasColumnName("evidence_json").HasColumnType("jsonb");
            b.Property(x => x.PathsJson).HasColumnName("paths_json").HasColumnType("jsonb");
            b.Property(x => x.CreatedAt).HasColumnName("created_at");
            b.HasOne<SourceVersion>().WithMany()
             .HasForeignKey(x => x.SourceVersionId).OnDelete(DeleteBehavior.Cascade);
            b.HasIndex(x => new { x.SourceVersionId, x.Type, x.Key }).IsUnique();
        });

        modelBuilder.Entity<GraphLink>(b =>
        {
            b.ToTable("graph_links");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.SourceVersionId).HasColumnName("source_version_id");
            b.Property(x => x.Relation).HasColumnName("relation").HasMaxLength(32).IsRequired();
            b.Property(x => x.FromEntityId).HasColumnName("from_entity_id");
            b.Property(x => x.ToEntityId).HasColumnName("to_entity_id");
            b.Property(x => x.Confidence).HasColumnName("confidence").HasMaxLength(16).IsRequired();
            b.Property(x => x.Origin).HasColumnName("origin").HasMaxLength(16).IsRequired();
            b.Property(x => x.AttrsJson).HasColumnName("attrs_json").HasColumnType("jsonb");
            b.Property(x => x.EvidenceJson).HasColumnName("evidence_json").HasColumnType("jsonb");
            b.HasOne<SourceVersion>().WithMany()
             .HasForeignKey(x => x.SourceVersionId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne(x => x.From).WithMany()
             .HasForeignKey(x => x.FromEntityId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne(x => x.To).WithMany()
             .HasForeignKey(x => x.ToEntityId).OnDelete(DeleteBehavior.Cascade);
            b.HasIndex(x => new { x.SourceVersionId, x.Relation, x.FromEntityId, x.ToEntityId }).IsUnique();
            b.HasIndex(x => x.ToEntityId);
        });

        modelBuilder.Entity<Subroutine>(b =>
        {
            b.ToTable("subroutines");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.SourceFileId).HasColumnName("source_file_id");
            b.Property(x => x.Name).HasColumnName("name").HasMaxLength(255).IsRequired();
            b.Property(x => x.Signature).HasColumnName("signature").HasMaxLength(2048).IsRequired();
            b.Property(x => x.LineStart).HasColumnName("line_start");
            b.Property(x => x.LineEnd).HasColumnName("line_end");
            b.Property(x => x.CommonBlockRefs).HasColumnName("common_block_refs").HasColumnType("jsonb");
            b.Property(x => x.CalledSubroutines).HasColumnName("called_subroutines").HasColumnType("jsonb");
            b.Property(x => x.IoPatterns).HasColumnName("io_patterns").HasColumnType("jsonb");
            b.Property(x => x.ParsedAstBlobUri).HasColumnName("parsed_ast_blob_uri").HasMaxLength(1024);
            b.Property(x => x.State).HasColumnName("state").HasMaxLength(32).IsRequired();
            b.Property(x => x.SourceLanguage).HasColumnName("source_language").HasMaxLength(32).IsRequired();
            b.HasOne(x => x.SourceFile).WithMany(f => f.Subroutines)
             .HasForeignKey(x => x.SourceFileId).OnDelete(DeleteBehavior.Cascade);
            b.HasIndex(x => new { x.SourceFileId, x.Name });
            b.HasIndex(x => x.State);
            b.HasIndex(x => x.SourceLanguage);
        });

        modelBuilder.Entity<RoutineDigest>(b =>
        {
            b.ToTable("routine_digests");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.SubroutineId).HasColumnName("subroutine_id");
            b.Property(x => x.SourceVersionId).HasColumnName("source_version_id");
            b.Property(x => x.Source).HasColumnName("source").HasMaxLength(16).IsRequired();
            b.Property(x => x.Purpose).HasColumnName("purpose").IsRequired();
            b.Property(x => x.ArchetypeHint).HasColumnName("archetype_hint").HasMaxLength(128);
            b.Property(x => x.ClaimKindsJson).HasColumnName("claim_kinds_json").HasColumnType("jsonb").IsRequired();
            b.Property(x => x.DataAccessJson).HasColumnName("data_access_json").HasColumnType("jsonb");
            b.Property(x => x.ModernizationFlagsJson).HasColumnName("modernization_flags_json").HasColumnType("jsonb");
            b.Property(x => x.Complexity).HasColumnName("complexity").HasMaxLength(16);
            b.Property(x => x.StructuralHash).HasColumnName("structural_hash").HasMaxLength(64);
            b.Property(x => x.NormalizedTokenCount).HasColumnName("normalized_token_count");
            b.Property(x => x.ExemplarSubroutineId).HasColumnName("exemplar_subroutine_id");
            b.Property(x => x.PromptVersion).HasColumnName("prompt_version").HasMaxLength(32);
            b.Property(x => x.Model).HasColumnName("model").HasMaxLength(128);
            b.Property(x => x.LlmCallId).HasColumnName("llm_call_id");
            b.Property(x => x.CreatedAt).HasColumnName("created_at");
            b.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            b.HasOne(x => x.Subroutine).WithMany().HasForeignKey(x => x.SubroutineId).OnDelete(DeleteBehavior.Cascade);
            b.HasIndex(x => x.SubroutineId).IsUnique();
            b.HasIndex(x => x.SourceVersionId);
            b.HasIndex(x => new { x.SourceVersionId, x.StructuralHash });
        });

        modelBuilder.Entity<Conversation>(b =>
        {
            b.ToTable("conversations");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.CorpusId).HasColumnName("corpus_id");
            b.Property(x => x.Kind).HasColumnName("kind").HasMaxLength(24).IsRequired();
            b.Property(x => x.RefId).HasColumnName("ref_id");
            b.Property(x => x.Title).HasColumnName("title").HasMaxLength(240).IsRequired();
            b.Property(x => x.CreatedAt).HasColumnName("created_at");
            b.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            b.Property(x => x.LastMessageAt).HasColumnName("last_message_at");
            b.Property(x => x.LastMessagePreview).HasColumnName("last_message_preview").HasMaxLength(280);
            b.Property(x => x.MessageCount).HasColumnName("message_count");
            b.HasOne(x => x.Corpus).WithMany().HasForeignKey(x => x.CorpusId).OnDelete(DeleteBehavior.Cascade);
            b.HasIndex(x => new { x.CorpusId, x.Kind });
            b.HasIndex(x => new { x.Kind, x.RefId });
        });

        modelBuilder.Entity<ConversationMessage>(b =>
        {
            b.ToTable("conversation_messages");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.ConversationId).HasColumnName("conversation_id");
            b.Property(x => x.Role).HasColumnName("role").HasMaxLength(16).IsRequired();
            b.Property(x => x.Agent).HasColumnName("agent").HasMaxLength(32);
            b.Property(x => x.Persona).HasColumnName("persona").HasMaxLength(32);
            b.Property(x => x.AuthorDisplay).HasColumnName("author_display").HasMaxLength(160);
            b.Property(x => x.Markdown).HasColumnName("markdown").IsRequired();
            b.Property(x => x.ArtifactsJson).HasColumnName("artifacts_json").HasColumnType("jsonb").IsRequired();
            b.Property(x => x.SuggestionsJson).HasColumnName("suggestions_json").HasColumnType("jsonb").IsRequired();
            b.Property(x => x.ToolCallsJson).HasColumnName("tool_calls_json").HasColumnType("jsonb").IsRequired();
            b.Property(x => x.PendingActionJson).HasColumnName("pending_action_json").HasColumnType("jsonb");
            b.Property(x => x.LlmTurnsJson).HasColumnName("llm_turns_json").HasColumnType("jsonb");
            b.Property(x => x.RunId).HasColumnName("run_id");
            b.Property(x => x.CreatedAt).HasColumnName("created_at");
            b.Property(x => x.HiddenAt).HasColumnName("hidden_at");
            b.Property(x => x.HiddenBy).HasColumnName("hidden_by").HasMaxLength(160);
            b.HasOne(x => x.Conversation).WithMany().HasForeignKey(x => x.ConversationId).OnDelete(DeleteBehavior.Cascade);
            b.HasIndex(x => new { x.ConversationId, x.CreatedAt });
        });

        modelBuilder.Entity<LlmCall>(b =>
        {
            b.ToTable("llm_calls");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.Provider).HasColumnName("provider").HasMaxLength(32).IsRequired();
            b.Property(x => x.Model).HasColumnName("model").HasMaxLength(128).IsRequired();
            b.Property(x => x.PromptTemplateId).HasColumnName("prompt_template_id").HasMaxLength(128).IsRequired();
            b.Property(x => x.PromptTemplateVersion).HasColumnName("prompt_template_version").HasMaxLength(32).IsRequired();
            b.Property(x => x.ProviderConfigVersion).HasColumnName("provider_config_version").HasMaxLength(256).IsRequired();
            b.Property(x => x.InputTokens).HasColumnName("input_tokens");
            b.Property(x => x.OutputTokens).HasColumnName("output_tokens");
            b.Property(x => x.CacheReadTokens).HasColumnName("cache_read_tokens");
            b.Property(x => x.CacheCreationTokens).HasColumnName("cache_creation_tokens");
            b.Property(x => x.LatencyMs).HasColumnName("latency_ms");
            b.Property(x => x.CostUsd).HasColumnName("cost_usd").HasColumnType("numeric(10,4)");
            b.Property(x => x.Status).HasColumnName("status").HasMaxLength(32).IsRequired();
            b.Property(x => x.ErrorCode).HasColumnName("error_code").HasMaxLength(128);
            b.Property(x => x.CalledBy).HasColumnName("called_by");
            b.Property(x => x.CalledAt).HasColumnName("called_at");
            b.HasIndex(x => x.CalledAt);
            b.HasIndex(x => new { x.Provider, x.CalledAt });
        });

        modelBuilder.Entity<Spec>(b =>
        {
            b.ToTable("specs");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.SubroutineId).HasColumnName("subroutine_id");
            b.Property(x => x.SourceVersionId).HasColumnName("source_version_id");
            b.Property(x => x.State).HasColumnName("state").HasMaxLength(32).IsRequired();
            b.Property(x => x.SpecJson).HasColumnName("spec_json").HasColumnType("jsonb").IsRequired();
            b.Property(x => x.LlmCallId).HasColumnName("llm_call_id");
            b.Property(x => x.CreatedBy).HasColumnName("created_by");
            b.Property(x => x.CreatedAt).HasColumnName("created_at");
            b.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            b.Property(x => x.PreviousSpecId).HasColumnName("previous_spec_id");
            b.Property(x => x.AssignedUserId).HasColumnName("assigned_user_id");
            b.Property(x => x.AssignedAt).HasColumnName("assigned_at");
            b.Property(x => x.AssignedBy).HasColumnName("assigned_by").HasMaxLength(160);
            b.Property(x => x.ContextJson).HasColumnName("context_json").HasColumnType("jsonb");

            b.HasOne(x => x.Subroutine).WithMany()
             .HasForeignKey(x => x.SubroutineId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne(x => x.LlmCall).WithMany()
             .HasForeignKey(x => x.LlmCallId).OnDelete(DeleteBehavior.SetNull);
            // Self-reference for re-sync lineage. ClientSetNull preserves the
            // audit trail if a prior spec is ever pruned (Phase D archival).
            b.HasOne<Spec>().WithMany()
             .HasForeignKey(x => x.PreviousSpecId).OnDelete(DeleteBehavior.ClientSetNull);

            // Phase C.3: one spec per subroutine still. Re-syncs that carry
            // a spec forward create a NEW subroutine row, so a brand-new
            // (SubroutineId, Spec) pair is what we insert — no constraint
            // conflict with the prior version's spec.
            b.HasIndex(x => x.SubroutineId).IsUnique();
        });

        modelBuilder.Entity<ClaimReview>(b =>
        {
            b.ToTable("claim_reviews");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.SpecId).HasColumnName("spec_id");
            b.Property(x => x.ClaimPath).HasColumnName("claim_path").HasMaxLength(512).IsRequired();
            b.Property(x => x.Action).HasColumnName("action").HasMaxLength(32).IsRequired();
            b.Property(x => x.Reason).HasColumnName("reason").HasMaxLength(2000);
            b.Property(x => x.EditedText).HasColumnName("edited_text").HasMaxLength(4000);
            b.Property(x => x.ReviewerId).HasColumnName("reviewer_id");
            b.Property(x => x.ReviewedAt).HasColumnName("reviewed_at");
            b.HasOne(x => x.Spec).WithMany().HasForeignKey(x => x.SpecId).OnDelete(DeleteBehavior.Cascade);
            // Phase B.3 simplification: one decision per claim_path; replaced
            // (instead of versioned) when the SME re-acts on the same claim.
            b.HasIndex(x => new { x.SpecId, x.ClaimPath }).IsUnique();
        });

        modelBuilder.Entity<Signature>(b =>
        {
            b.ToTable("signatures");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.SpecId).HasColumnName("spec_id");
            b.Property(x => x.SignerId).HasColumnName("signer_id");
            b.Property(x => x.SignerDisplay).HasColumnName("signer_display").HasMaxLength(160).IsRequired();
            b.Property(x => x.SignedAt).HasColumnName("signed_at");
            b.Property(x => x.SourceVersionHash).HasColumnName("source_version_hash").HasMaxLength(120).IsRequired();
            b.Property(x => x.SpecCanonicalHash).HasColumnName("spec_canonical_hash").HasMaxLength(120).IsRequired();
            b.Property(x => x.SignatureBytes).HasColumnName("signature_bytes").IsRequired();
            b.Property(x => x.SignatureKeyId).HasColumnName("signature_key_id").HasMaxLength(120).IsRequired();
            b.Property(x => x.Algorithm).HasColumnName("algorithm").HasMaxLength(32).IsRequired();
            b.Property(x => x.SignedBlobUri).HasColumnName("signed_blob_uri").HasMaxLength(1024).IsRequired();
            b.Property(x => x.Bulk).HasColumnName("bulk").HasDefaultValue(false);
            b.HasOne(x => x.Spec).WithMany().HasForeignKey(x => x.SpecId).OnDelete(DeleteBehavior.Cascade);
            b.HasIndex(x => x.SpecId).IsUnique();  // one signature per spec
        });

        modelBuilder.Entity<SigningKey>(b =>
        {
            b.ToTable("signing_keys");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id").HasMaxLength(120);
            b.Property(x => x.Algorithm).HasColumnName("algorithm").HasMaxLength(32).IsRequired();
            b.Property(x => x.PublicKeyPem).HasColumnName("public_key_pem").IsRequired();
            b.Property(x => x.PrivateKeyPem).HasColumnName("private_key_pem").IsRequired();
            b.Property(x => x.CreatedAt).HasColumnName("created_at");
        });

        modelBuilder.Entity<Scaffold>(b =>
        {
            b.ToTable("scaffolds");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.SpecId).HasColumnName("spec_id");
            b.Property(x => x.State).HasColumnName("state").HasMaxLength(32).IsRequired();
            b.Property(x => x.LlmCallId).HasColumnName("llm_call_id");
            b.Property(x => x.TargetPlatform).HasColumnName("target_platform").HasMaxLength(32).IsRequired();
            b.Property(x => x.PackageBlobUri).HasColumnName("package_blob_uri").HasMaxLength(1024).IsRequired();
            b.Property(x => x.FileCount).HasColumnName("file_count");
            b.Property(x => x.TotalLines).HasColumnName("total_lines");
            b.Property(x => x.TodoCount).HasColumnName("todo_count");
            b.Property(x => x.GitBranch).HasColumnName("git_branch").HasMaxLength(255);
            b.Property(x => x.GitCommitHash).HasColumnName("git_commit_hash").HasMaxLength(64);
            b.Property(x => x.GitCommitUrl).HasColumnName("git_commit_url").HasMaxLength(1024);
            b.Property(x => x.GeneratedBy).HasColumnName("generated_by");
            b.Property(x => x.GeneratedAt).HasColumnName("generated_at");
            b.Property(x => x.ContextJson).HasColumnName("context_json").HasColumnType("jsonb");
            b.HasOne(x => x.Spec).WithMany().HasForeignKey(x => x.SpecId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne(x => x.LlmCall).WithMany().HasForeignKey(x => x.LlmCallId).OnDelete(DeleteBehavior.SetNull);
            // Phase 15.1 — a spec can be scaffolded onto several target
            // stacks independently (e.g. dotnet8 AND angular-dotnet8), so the
            // uniqueness constraint is per (spec, target) — not per spec
            // alone (the old Phase B.4 constraint), which made generating a
            // second target silently overwrite the first.
            b.HasIndex(x => new { x.SpecId, x.TargetPlatform }).IsUnique();
        });

        modelBuilder.Entity<ModuleAssembly>(b =>
        {
            b.ToTable("assemblies");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.CorpusId).HasColumnName("corpus_id");
            b.Property(x => x.SourceVersionId).HasColumnName("source_version_id");
            b.Property(x => x.Name).HasColumnName("name").HasMaxLength(200).IsRequired();
            b.Property(x => x.TargetStack).HasColumnName("target_stack").HasMaxLength(64).IsRequired();
            b.Property(x => x.State).HasColumnName("state").HasMaxLength(32).IsRequired();
            b.Property(x => x.SelectionJson).HasColumnName("selection_json").HasColumnType("text").IsRequired();
            b.Property(x => x.ReportJson).HasColumnName("report_json").HasColumnType("text");
            b.Property(x => x.PackageBlobUri).HasColumnName("package_blob_uri").HasMaxLength(1024);
            b.Property(x => x.GateLogBlobUri).HasColumnName("gate_log_blob_uri").HasMaxLength(1024);
            b.Property(x => x.UnitCount).HasColumnName("unit_count");
            b.Property(x => x.ExcludedCount).HasColumnName("excluded_count");
            b.Property(x => x.FileCount).HasColumnName("file_count");
            b.Property(x => x.CompileStatus).HasColumnName("compile_status").HasMaxLength(32);
            b.Property(x => x.TestStatus).HasColumnName("test_status").HasMaxLength(32);
            b.Property(x => x.TestsTotal).HasColumnName("tests_total");
            b.Property(x => x.TestsFailed).HasColumnName("tests_failed");
            b.Property(x => x.Summary).HasColumnName("summary").HasMaxLength(1024).IsRequired();
            b.Property(x => x.AcceptanceJson).HasColumnName("acceptance_json").HasColumnType("jsonb");
            b.Property(x => x.CreatedBy).HasColumnName("created_by").HasMaxLength(200);
            b.Property(x => x.CreatedAt).HasColumnName("created_at");
            b.Property(x => x.CompletedAt).HasColumnName("completed_at");
            b.HasIndex(x => new { x.CorpusId, x.CreatedAt });
        });

        modelBuilder.Entity<QualityDecision>(b =>
        {
            b.ToTable("quality_decisions");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.ScaffoldId).HasColumnName("scaffold_id");
            b.Property(x => x.FindingKey).HasColumnName("finding_key").HasMaxLength(64).IsRequired();
            b.Property(x => x.Rule).HasColumnName("rule").HasMaxLength(200).IsRequired();
            b.Property(x => x.File).HasColumnName("file").HasMaxLength(1024).IsRequired();
            b.Property(x => x.Line).HasColumnName("line");
            b.Property(x => x.Message).HasColumnName("message").HasColumnType("text").IsRequired();
            b.Property(x => x.Severity).HasColumnName("severity").HasMaxLength(32).IsRequired();
            b.Property(x => x.Decision).HasColumnName("decision").HasMaxLength(32).IsRequired();
            b.Property(x => x.Reason).HasColumnName("reason").HasColumnType("text").IsRequired();
            b.Property(x => x.DecidedBy).HasColumnName("decided_by").HasMaxLength(200).IsRequired();
            b.Property(x => x.DecidedByPersona).HasColumnName("decided_by_persona").HasMaxLength(32).IsRequired();
            b.Property(x => x.DecidedAt).HasColumnName("decided_at");
            b.Property(x => x.ValidationRunId).HasColumnName("validation_run_id");
            b.Property(x => x.RevokedAt).HasColumnName("revoked_at");
            b.Property(x => x.RevokedBy).HasColumnName("revoked_by").HasMaxLength(200);
            b.Property(x => x.RevokeReason).HasColumnName("revoke_reason").HasColumnType("text");
            b.HasIndex(x => new { x.ScaffoldId, x.FindingKey });
        });

        modelBuilder.Entity<QualityTriageRow>(b =>
        {
            b.ToTable("quality_triage");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.ValidationRunId).HasColumnName("validation_run_id");
            b.Property(x => x.ScaffoldId).HasColumnName("scaffold_id");
            b.Property(x => x.ItemsJson).HasColumnName("items_json").HasColumnType("jsonb").IsRequired();
            b.Property(x => x.Model).HasColumnName("model").HasMaxLength(100).IsRequired();
            b.Property(x => x.LlmCallId).HasColumnName("llm_call_id");
            b.Property(x => x.CostUsd).HasColumnName("cost_usd").HasPrecision(12, 6);
            b.Property(x => x.CreatedBy).HasColumnName("created_by").HasMaxLength(200);
            b.Property(x => x.CreatedAt).HasColumnName("created_at");
            b.HasIndex(x => new { x.ValidationRunId, x.CreatedAt });
        });

        modelBuilder.Entity<ValidationRun>(b =>
        {
            b.ToTable("validation_runs");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.ScaffoldId).HasColumnName("scaffold_id");
            b.Property(x => x.SpecId).HasColumnName("spec_id");
            b.Property(x => x.Stage).HasColumnName("stage").HasMaxLength(32).IsRequired();
            b.Property(x => x.Status).HasColumnName("status").HasMaxLength(32).IsRequired();
            b.Property(x => x.Summary).HasColumnName("summary").HasMaxLength(1024).IsRequired();
            b.Property(x => x.LogBlobUri).HasColumnName("log_blob_uri").HasMaxLength(1024);
            b.Property(x => x.ErrorCode).HasColumnName("error_code").HasMaxLength(128);
            b.Property(x => x.MetricsJson).HasColumnName("metrics_json").HasColumnType("jsonb");
            b.Property(x => x.StartedBy).HasColumnName("started_by");
            b.Property(x => x.StartedAt).HasColumnName("started_at");
            b.Property(x => x.CompletedAt).HasColumnName("completed_at");

            b.HasOne(x => x.Scaffold).WithMany().HasForeignKey(x => x.ScaffoldId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne(x => x.Spec).WithMany().HasForeignKey(x => x.SpecId).OnDelete(DeleteBehavior.Cascade);

            // Report-card query: WHERE scaffold_id = :id ORDER BY started_at DESC,
            // typically pulling the latest run per stage.
            b.HasIndex(x => new { x.ScaffoldId, x.Stage, x.StartedAt });
            b.HasIndex(x => new { x.SpecId, x.StartedAt });
        });

        modelBuilder.Entity<Comment>(b =>
        {
            b.ToTable("comments");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.SpecId).HasColumnName("spec_id");
            b.Property(x => x.ClaimPath).HasColumnName("claim_path").HasMaxLength(512);
            b.Property(x => x.ParentCommentId).HasColumnName("parent_comment_id");
            b.Property(x => x.Body).HasColumnName("body").IsRequired();
            b.Property(x => x.MentionedPersonas).HasColumnName("mentioned_personas").HasColumnType("jsonb").IsRequired();
            b.Property(x => x.AuthorId).HasColumnName("author_id");
            b.Property(x => x.AuthorPersona).HasColumnName("author_persona").HasMaxLength(32).IsRequired();
            b.Property(x => x.AuthorDisplay).HasColumnName("author_display").HasMaxLength(160).IsRequired();
            b.Property(x => x.CreatedAt).HasColumnName("created_at");
            b.Property(x => x.EditedAt).HasColumnName("edited_at");
            b.Property(x => x.ResolvedAt).HasColumnName("resolved_at");
            b.Property(x => x.ResolvedByPersona).HasColumnName("resolved_by_persona").HasMaxLength(32);
            b.Property(x => x.DeletedAt).HasColumnName("deleted_at");

            b.HasOne(x => x.Spec).WithMany().HasForeignKey(x => x.SpecId).OnDelete(DeleteBehavior.Cascade);
            // Self-FK for replies. ClientSetNull keeps the row when its parent is hard-deleted
            // (we soft-delete normally; this is a defensive default).
            b.HasOne<Comment>().WithMany()
             .HasForeignKey(x => x.ParentCommentId).OnDelete(DeleteBehavior.ClientSetNull);

            b.HasIndex(x => new { x.SpecId, x.CreatedAt });
            b.HasIndex(x => new { x.SpecId, x.ClaimPath });
            b.HasIndex(x => x.ParentCommentId);
        });

        modelBuilder.Entity<Notification>(b =>
        {
            b.ToTable("notifications");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.RecipientPersona).HasColumnName("recipient_persona").HasMaxLength(32).IsRequired();
            b.Property(x => x.Type).HasColumnName("type").HasMaxLength(64).IsRequired();
            b.Property(x => x.TargetType).HasColumnName("target_type").HasMaxLength(64).IsRequired();
            b.Property(x => x.TargetId).HasColumnName("target_id");
            b.Property(x => x.Payload).HasColumnName("payload").HasColumnType("jsonb").IsRequired();
            b.Property(x => x.CreatedAt).HasColumnName("created_at");
            b.Property(x => x.ReadAt).HasColumnName("read_at");
            b.Property(x => x.ActorPersona).HasColumnName("actor_persona").HasMaxLength(32);
            b.Property(x => x.ActorDisplay).HasColumnName("actor_display").HasMaxLength(160);

            // Inbox query: WHERE recipient_persona = :p AND read_at IS NULL ORDER BY created_at DESC.
            b.HasIndex(x => new { x.RecipientPersona, x.ReadAt, x.CreatedAt });
            b.HasIndex(x => new { x.TargetType, x.TargetId });
            b.Property(x => x.RecipientUserKey).HasColumnName("recipient_user_key").HasMaxLength(80);
            b.HasIndex(x => x.RecipientUserKey);
        });

        modelBuilder.Entity<NotificationRead>(b =>
        {
            b.ToTable("notification_reads");
            b.HasKey(x => new { x.NotificationId, x.UserKey });
            b.Property(x => x.NotificationId).HasColumnName("notification_id");
            b.Property(x => x.UserKey).HasColumnName("user_key").HasMaxLength(80);
            b.Property(x => x.ReadAt).HasColumnName("read_at");
            b.HasIndex(x => x.UserKey);
        });

        modelBuilder.Entity<ProjectDecision>(b =>
        {
            b.ToTable("project_decisions");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.CorpusId).HasColumnName("corpus_id");
            b.Property(x => x.Version).HasColumnName("version");
            b.Property(x => x.TargetStack).HasColumnName("target_stack").HasMaxLength(64).IsRequired();
            b.Property(x => x.Mode).HasColumnName("mode").HasMaxLength(16).IsRequired();
            b.Property(x => x.ScopeKind).HasColumnName("scope_kind").HasMaxLength(16).IsRequired();
            b.Property(x => x.ScopeJson).HasColumnName("scope_json").IsRequired();
            b.Property(x => x.UseTemplates).HasColumnName("use_templates");
            b.Property(x => x.Rationale).HasColumnName("rationale").IsRequired();
            b.Property(x => x.DecidedBy).HasColumnName("decided_by").HasMaxLength(160).IsRequired();
            b.Property(x => x.DecidedByPersona).HasColumnName("decided_by_persona").HasMaxLength(32).IsRequired();
            b.Property(x => x.DecidedAt).HasColumnName("decided_at");
            b.Property(x => x.SupersededAt).HasColumnName("superseded_at");
            b.Property(x => x.SupersededBy).HasColumnName("superseded_by");
            b.HasIndex(x => new { x.CorpusId, x.DecidedAt });
        });

        modelBuilder.Entity<WorkflowDeferral>(b =>
        {
            b.ToTable("workflow_deferrals");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.CorpusId).HasColumnName("corpus_id");
            b.Property(x => x.SubroutineId).HasColumnName("subroutine_id");
            b.Property(x => x.Reason).HasColumnName("reason").IsRequired();
            b.Property(x => x.DeferredBy).HasColumnName("deferred_by").HasMaxLength(160).IsRequired();
            b.Property(x => x.DeferredByPersona).HasColumnName("deferred_by_persona").HasMaxLength(32).IsRequired();
            b.Property(x => x.DeferredAt).HasColumnName("deferred_at");
            b.Property(x => x.LiftedAt).HasColumnName("lifted_at");
            b.HasIndex(x => new { x.CorpusId, x.SubroutineId });
        });

        modelBuilder.Entity<EquivalenceReview>(b =>
        {
            b.ToTable("equivalence_reviews");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.CorpusId).HasColumnName("corpus_id");
            b.Property(x => x.SubroutineId).HasColumnName("subroutine_id");
            b.Property(x => x.ValidationRunId).HasColumnName("validation_run_id");
            b.Property(x => x.Verdict).HasColumnName("verdict").HasMaxLength(16).IsRequired();
            b.Property(x => x.Reason).HasColumnName("reason").IsRequired();
            b.Property(x => x.ReviewedBy).HasColumnName("reviewed_by").HasMaxLength(160).IsRequired();
            b.Property(x => x.ReviewedByPersona).HasColumnName("reviewed_by_persona").HasMaxLength(32).IsRequired();
            b.Property(x => x.ReviewedAt).HasColumnName("reviewed_at");
            b.HasIndex(x => new { x.CorpusId, x.SubroutineId });
        });

        modelBuilder.Entity<WorkflowOverrideGrant>(b =>
        {
            b.ToTable("workflow_override_grants");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.CorpusId).HasColumnName("corpus_id");
            b.Property(x => x.Action).HasColumnName("action").HasMaxLength(32).IsRequired();
            b.Property(x => x.Reason).HasColumnName("reason").IsRequired();
            b.Property(x => x.GrantedBy).HasColumnName("granted_by").HasMaxLength(160).IsRequired();
            b.Property(x => x.GrantedByPersona).HasColumnName("granted_by_persona").HasMaxLength(32).IsRequired();
            b.Property(x => x.GrantedAt).HasColumnName("granted_at");
            b.Property(x => x.ExpiresAt).HasColumnName("expires_at");
            b.Property(x => x.RevokedAt).HasColumnName("revoked_at");
            b.Property(x => x.RevokedBy).HasColumnName("revoked_by").HasMaxLength(160);
            b.HasIndex(x => x.CorpusId);
        });
        // W6: generated closing reports, one row per version.
        modelBuilder.Entity<ClosingReportRecord>(b =>
        {
            b.ToTable("closing_reports");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.CorpusId).HasColumnName("corpus_id");
            b.Property(x => x.Version).HasColumnName("version");
            b.Property(x => x.SourceVersionId).HasColumnName("source_version_id");
            b.Property(x => x.Complete).HasColumnName("complete");
            b.Property(x => x.Fingerprint).HasColumnName("fingerprint").HasMaxLength(64).IsRequired();
            b.Property(x => x.Summary).HasColumnName("summary").IsRequired();
            b.Property(x => x.ReportJson).HasColumnName("report_json").IsRequired();
            b.Property(x => x.Markdown).HasColumnName("markdown").IsRequired();
            b.Property(x => x.GeneratedBy).HasColumnName("generated_by").HasMaxLength(160).IsRequired();
            b.Property(x => x.GeneratedByPersona).HasColumnName("generated_by_persona").HasMaxLength(32).IsRequired();
            b.Property(x => x.GeneratedAt).HasColumnName("generated_at");
            b.HasIndex(x => new { x.CorpusId, x.Version }).IsUnique();
        });
        modelBuilder.Entity<SpecFollow>(b =>
        {
            b.ToTable("spec_follows");
            b.HasKey(x => new { x.SpecId, x.UserKey });
            b.Property(x => x.SpecId).HasColumnName("spec_id");
            b.Property(x => x.UserKey).HasColumnName("user_key").HasMaxLength(80);
            b.Property(x => x.RecipientPersona).HasColumnName("recipient_persona").HasMaxLength(32);
            b.Property(x => x.CreatedAt).HasColumnName("created_at");
            b.HasIndex(x => x.UserKey);
        });

        modelBuilder.Entity<AuditEvent>(b =>
        {
            b.ToTable("audit_events");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.EventType).HasColumnName("event_type").HasMaxLength(64).IsRequired();
            b.Property(x => x.ActorId).HasColumnName("actor_id");
            b.Property(x => x.ActorPersona).HasColumnName("actor_persona").HasMaxLength(32).IsRequired();
            b.Property(x => x.ActorDisplay).HasColumnName("actor_display").HasMaxLength(160).IsRequired();
            b.Property(x => x.TargetType).HasColumnName("target_type").HasMaxLength(64).IsRequired();
            b.Property(x => x.TargetId).HasColumnName("target_id");
            b.Property(x => x.Payload).HasColumnName("payload").HasColumnType("jsonb").IsRequired();
            b.Property(x => x.OccurredAt).HasColumnName("occurred_at");
            b.Property(x => x.IpAddress).HasColumnName("ip_address").HasMaxLength(64);
            b.Property(x => x.UserAgent).HasColumnName("user_agent").HasMaxLength(512);

            b.HasIndex(x => new { x.TargetType, x.TargetId, x.OccurredAt });
            b.HasIndex(x => new { x.EventType, x.OccurredAt });
            b.HasIndex(x => x.OccurredAt);
        });

        modelBuilder.Entity<GoldenDatasetEntry>(b =>
        {
            b.ToTable("golden_dataset_entries");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.EntryId).HasColumnName("entry_id").HasMaxLength(128).IsRequired();
            b.Property(x => x.SchemaId).HasColumnName("schema_id").HasMaxLength(32).IsRequired();
            b.Property(x => x.Title).HasColumnName("title").HasMaxLength(256).IsRequired();
            b.Property(x => x.TrapCategory).HasColumnName("trap_category").HasMaxLength(64).IsRequired();
            b.Property(x => x.Difficulty).HasColumnName("difficulty").HasMaxLength(16).IsRequired();
            b.Property(x => x.SourcePath).HasColumnName("source_path").HasMaxLength(512).IsRequired();
            b.Property(x => x.SourceContent).HasColumnName("source_content").IsRequired();
            b.Property(x => x.SourceLines).HasColumnName("source_lines").HasMaxLength(32).IsRequired();
            b.Property(x => x.ExpectedClaimsJson).HasColumnName("expected_claims").HasColumnType("jsonb").IsRequired();
            b.Property(x => x.CanonicalInputsJson).HasColumnName("canonical_inputs").HasColumnType("jsonb").IsRequired();
            b.Property(x => x.Notes).HasColumnName("notes").IsRequired();
            b.Property(x => x.Status).HasColumnName("status").HasMaxLength(32).IsRequired();
            b.Property(x => x.CreatedAt).HasColumnName("created_at");
            b.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            b.Property(x => x.UpdatedBy).HasColumnName("updated_by").HasMaxLength(160);

            // EntryId is the natural key from YAML — must be unique so the
            // idempotent seeder can find-or-create by id.
            b.HasIndex(x => x.EntryId).IsUnique();
            // Common filters: list-by-schema and list-by-status from the
            // Admin UI; trap category for "show me all numeric/rounded traps".
            b.HasIndex(x => new { x.SchemaId, x.Status });
            b.HasIndex(x => x.TrapCategory);
        });

        modelBuilder.Entity<GoldenDatasetRun>(b =>
        {
            b.ToTable("golden_dataset_runs");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.EntryId).HasColumnName("entry_id").IsRequired();
            b.Property(x => x.LlmCallId).HasColumnName("llm_call_id");
            b.Property(x => x.PromptId).HasColumnName("prompt_id").HasMaxLength(128).IsRequired();
            b.Property(x => x.PromptVersion).HasColumnName("prompt_version").HasMaxLength(32).IsRequired();
            b.Property(x => x.ModelName).HasColumnName("model_name").HasMaxLength(128).IsRequired();
            b.Property(x => x.Matched).HasColumnName("matched");
            b.Property(x => x.Total).HasColumnName("total");
            b.Property(x => x.Score).HasColumnName("score");
            b.Property(x => x.DetailJson).HasColumnName("detail").HasColumnType("jsonb").IsRequired();
            b.Property(x => x.StartedAt).HasColumnName("started_at");
            b.Property(x => x.CompletedAt).HasColumnName("completed_at");
            b.Property(x => x.TriggeredBy).HasColumnName("triggered_by").HasMaxLength(160);

            b.HasOne<GoldenDatasetEntry>().WithMany()
             .HasForeignKey(x => x.EntryId).OnDelete(DeleteBehavior.Cascade);

            // Score-over-time chart: filter by (prompt, version) ordered
            // by completed_at; per-entry detail: filter by entry_id.
            b.HasIndex(x => new { x.PromptId, x.PromptVersion, x.CompletedAt });
            b.HasIndex(x => new { x.EntryId, x.CompletedAt });
        });

        modelBuilder.Entity<HarmonisationRun>(b =>
        {
            b.ToTable("harmonisation_runs");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.CorpusId).HasColumnName("corpus_id").IsRequired();
            b.Property(x => x.SourceVersionId).HasColumnName("source_version_id").IsRequired();
            b.Property(x => x.Status).HasColumnName("status").HasMaxLength(32).IsRequired();
            b.Property(x => x.PromptId).HasColumnName("prompt_id").HasMaxLength(128).IsRequired();
            b.Property(x => x.PromptVersion).HasColumnName("prompt_version").HasMaxLength(32).IsRequired();
            b.Property(x => x.ModelName).HasColumnName("model_name").HasMaxLength(128).IsRequired();
            b.Property(x => x.InputTokens).HasColumnName("input_tokens");
            b.Property(x => x.OutputTokens).HasColumnName("output_tokens");
            b.Property(x => x.CacheReadTokens).HasColumnName("cache_read_tokens");
            b.Property(x => x.CacheCreationTokens).HasColumnName("cache_creation_tokens");
            b.Property(x => x.SpecCount).HasColumnName("spec_count");
            b.Property(x => x.FindingCount).HasColumnName("finding_count");
            b.Property(x => x.Summary).HasColumnName("summary").IsRequired();
            b.Property(x => x.ErrorMessage).HasColumnName("error_message");
            b.Property(x => x.TriggeredBy).HasColumnName("triggered_by").HasMaxLength(160);
            b.Property(x => x.StartedAt).HasColumnName("started_at");
            b.Property(x => x.CompletedAt).HasColumnName("completed_at");

            b.HasIndex(x => new { x.CorpusId, x.CompletedAt });
        });

        modelBuilder.Entity<HarmonisationFinding>(b =>
        {
            b.ToTable("harmonisation_findings");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.HarmonisationRunId).HasColumnName("harmonisation_run_id").IsRequired();
            b.Property(x => x.Category).HasColumnName("category").HasMaxLength(64).IsRequired();
            b.Property(x => x.Severity).HasColumnName("severity").HasMaxLength(16).IsRequired();
            b.Property(x => x.Title).HasColumnName("title").HasMaxLength(256).IsRequired();
            b.Property(x => x.Detail).HasColumnName("detail").IsRequired();
            b.Property(x => x.AffectedSpecIdsJson).HasColumnName("affected_spec_ids").HasColumnType("jsonb").IsRequired();
            b.Property(x => x.Status).HasColumnName("status").HasMaxLength(16).IsRequired();
            b.Property(x => x.AdminNote).HasColumnName("admin_note");
            b.Property(x => x.CreatedAt).HasColumnName("created_at");
            b.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            b.Property(x => x.UpdatedBy).HasColumnName("updated_by").HasMaxLength(160);

            b.HasOne<HarmonisationRun>().WithMany()
             .HasForeignKey(x => x.HarmonisationRunId).OnDelete(DeleteBehavior.Cascade);
            b.HasIndex(x => new { x.HarmonisationRunId, x.Severity });
            b.HasIndex(x => new { x.HarmonisationRunId, x.Status });
        });

        modelBuilder.Entity<MigrationPlan>(b =>
        {
            b.ToTable("migration_plans");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.CorpusId).HasColumnName("corpus_id").IsRequired();
            b.Property(x => x.SourceVersionId).HasColumnName("source_version_id").IsRequired();
            b.Property(x => x.Status).HasColumnName("status").HasMaxLength(16).IsRequired();
            b.Property(x => x.StrategyName).HasColumnName("strategy_name").HasMaxLength(64).IsRequired();
            b.Property(x => x.StrategyOptionsJson).HasColumnName("strategy_options").HasColumnType("jsonb").IsRequired();
            b.Property(x => x.TotalRoutines).HasColumnName("total_routines");
            b.Property(x => x.TotalWaves).HasColumnName("total_waves");
            b.Property(x => x.Summary).HasColumnName("summary").IsRequired();
            b.Property(x => x.GeneratedBy).HasColumnName("generated_by").HasMaxLength(160);
            b.Property(x => x.ApprovedBy).HasColumnName("approved_by").HasMaxLength(160);
            b.Property(x => x.CreatedAt).HasColumnName("created_at");
            b.Property(x => x.ApprovedAt).HasColumnName("approved_at");
            b.Property(x => x.ArchivedAt).HasColumnName("archived_at");

            b.HasIndex(x => new { x.CorpusId, x.Status });
            b.HasIndex(x => new { x.SourceVersionId, x.Status });
        });

        modelBuilder.Entity<MigrationWave>(b =>
        {
            b.ToTable("migration_waves");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.MigrationPlanId).HasColumnName("migration_plan_id").IsRequired();
            b.Property(x => x.WaveNumber).HasColumnName("wave_number");
            b.Property(x => x.Name).HasColumnName("name").HasMaxLength(256).IsRequired();
            b.Property(x => x.PlannedRoutineIdsJson).HasColumnName("planned_routine_ids").HasColumnType("jsonb").IsRequired();
            b.Property(x => x.Status).HasColumnName("status").HasMaxLength(16).IsRequired();
            b.Property(x => x.TargetStartDate).HasColumnName("target_start_date");
            b.Property(x => x.TargetEndDate).HasColumnName("target_end_date");
            b.Property(x => x.ActualCompletedAt).HasColumnName("actual_completed_at");
            b.Property(x => x.RoutineCount).HasColumnName("routine_count");

            b.HasOne<MigrationPlan>().WithMany()
             .HasForeignKey(x => x.MigrationPlanId).OnDelete(DeleteBehavior.Cascade);
            b.HasIndex(x => new { x.MigrationPlanId, x.WaveNumber });
        });

        modelBuilder.Entity<WorkRun>(b =>
        {
            b.ToTable("work_runs");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.Kind).HasColumnName("kind").HasMaxLength(32).IsRequired();
            b.Property(x => x.CorpusId).HasColumnName("corpus_id").IsRequired();
            b.Property(x => x.ConversationId).HasColumnName("conversation_id");
            b.Property(x => x.MigrationWaveId).HasColumnName("migration_wave_id");
            b.Property(x => x.Label).HasColumnName("label").HasMaxLength(256).IsRequired();
            b.Property(x => x.State).HasColumnName("state").HasMaxLength(16).IsRequired();
            b.Property(x => x.Persona).HasColumnName("persona").HasMaxLength(16).IsRequired();
            b.Property(x => x.DisplayName).HasColumnName("display_name").HasMaxLength(160).IsRequired();
            b.Property(x => x.TargetStack).HasColumnName("target_stack").HasMaxLength(64);
            b.Property(x => x.StagesJson).HasColumnName("stages_json").HasColumnType("jsonb").IsRequired();
            b.Property(x => x.CapsJson).HasColumnName("caps_json").HasColumnType("jsonb").IsRequired();
            b.Property(x => x.BudgetUsd).HasColumnName("budget_usd").HasColumnType("numeric(12,4)");
            b.Property(x => x.CostUsd).HasColumnName("cost_usd").HasColumnType("numeric(12,4)");
            b.Property(x => x.Calls).HasColumnName("calls");
            b.Property(x => x.InputTokens).HasColumnName("input_tokens");
            b.Property(x => x.OutputTokens).HasColumnName("output_tokens");
            b.Property(x => x.MetricsJson).HasColumnName("metrics_json").HasColumnType("jsonb");
            b.Property(x => x.Summary).HasColumnName("summary").HasMaxLength(1024).IsRequired();
            b.Property(x => x.CreatedAt).HasColumnName("created_at");
            b.Property(x => x.CompletedAt).HasColumnName("completed_at");
            b.HasOne<Corpus>().WithMany().HasForeignKey(x => x.CorpusId).OnDelete(DeleteBehavior.Cascade);
            b.HasIndex(x => new { x.CorpusId, x.CreatedAt });
        });

        modelBuilder.Entity<WorkItem>(b =>
        {
            b.ToTable("work_items");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.RunId).HasColumnName("run_id").IsRequired();
            b.Property(x => x.Kind).HasColumnName("kind").HasMaxLength(24).IsRequired();
            b.Property(x => x.SubjectId).HasColumnName("subject_id").IsRequired();
            b.Property(x => x.SubjectName).HasColumnName("subject_name").HasMaxLength(256).IsRequired();
            b.Property(x => x.DependsOn).HasColumnName("depends_on").HasColumnType("uuid[]").IsRequired();
            b.Property(x => x.State).HasColumnName("state").HasMaxLength(16).IsRequired();
            b.Property(x => x.Lane).HasColumnName("lane").HasMaxLength(16).IsRequired();
            b.Property(x => x.Priority).HasColumnName("priority");
            b.Property(x => x.LeaseOwner).HasColumnName("lease_owner").HasMaxLength(128);
            b.Property(x => x.LeaseExpiresAt).HasColumnName("lease_expires_at");
            b.Property(x => x.HeartbeatAt).HasColumnName("heartbeat_at");
            b.Property(x => x.Attempts).HasColumnName("attempts");
            b.Property(x => x.MaxAttempts).HasColumnName("max_attempts");
            b.Property(x => x.NotBefore).HasColumnName("not_before");
            b.Property(x => x.Error).HasColumnName("error").HasMaxLength(4000);
            b.Property(x => x.ResultJson).HasColumnName("result_json").HasColumnType("jsonb");
            b.Property(x => x.CostUsd).HasColumnName("cost_usd").HasColumnType("numeric(12,4)");
            b.Property(x => x.Calls).HasColumnName("calls");
            b.Property(x => x.InputTokens).HasColumnName("input_tokens");
            b.Property(x => x.OutputTokens).HasColumnName("output_tokens");
            b.Property(x => x.CreatedAt).HasColumnName("created_at");
            b.Property(x => x.StartedAt).HasColumnName("started_at");
            b.Property(x => x.CompletedAt).HasColumnName("completed_at");
            b.HasOne<WorkRun>().WithMany().HasForeignKey(x => x.RunId).OnDelete(DeleteBehavior.Cascade);
            b.HasIndex(x => new { x.RunId, x.State });
            b.HasIndex(x => new { x.State, x.Kind, x.Priority });
        });

        modelBuilder.Entity<DocSection>(b =>
        {
            b.ToTable("doc_sections");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.CorpusId).HasColumnName("corpus_id");
            b.Property(x => x.SourceVersionId).HasColumnName("source_version_id");
            b.Property(x => x.SectionKind).HasColumnName("section_kind").HasMaxLength(32).IsRequired();
            b.Property(x => x.Scope).HasColumnName("scope").HasMaxLength(16).IsRequired();
            b.Property(x => x.SubroutineId).HasColumnName("subroutine_id");
            b.Property(x => x.ModuleName).HasColumnName("module_name").HasMaxLength(256);
            b.Property(x => x.State).HasColumnName("state").HasMaxLength(32).IsRequired();
            b.Property(x => x.PayloadJson).HasColumnName("payload_json").HasColumnType("jsonb").IsRequired();
            b.Property(x => x.RenderedMarkdown).HasColumnName("rendered_markdown");
            b.Property(x => x.LlmCallId).HasColumnName("llm_call_id");
            b.Property(x => x.GenerationRunId).HasColumnName("generation_run_id");
            b.Property(x => x.SignatureId).HasColumnName("signature_id");
            b.Property(x => x.CreatedBy).HasColumnName("created_by");
            b.Property(x => x.CreatedAt).HasColumnName("created_at");
            b.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            b.Property(x => x.PreviousSectionId).HasColumnName("previous_section_id");
            b.Property(x => x.QualityJson).HasColumnName("quality_json").HasColumnType("jsonb");

            b.HasOne(x => x.Corpus).WithMany().HasForeignKey(x => x.CorpusId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne(x => x.Subroutine).WithMany().HasForeignKey(x => x.SubroutineId).OnDelete(DeleteBehavior.SetNull);
            b.HasOne(x => x.LlmCall).WithMany().HasForeignKey(x => x.LlmCallId).OnDelete(DeleteBehavior.SetNull);
            // Re-sync lineage, mirrors Spec's PreviousSpecId pattern.
            b.HasOne<DocSection>().WithMany()
             .HasForeignKey(x => x.PreviousSectionId).OnDelete(DeleteBehavior.ClientSetNull);

            // Main list queries: per-corpus by section_kind, per-corpus by state
            // (review queue), per-subroutine for the routine-detail page.
            b.HasIndex(x => new { x.CorpusId, x.SectionKind });
            b.HasIndex(x => new { x.CorpusId, x.State });
            b.HasIndex(x => x.SubroutineId);
            b.HasIndex(x => x.GenerationRunId);
        });

        modelBuilder.Entity<DocGenerationRun>(b =>
        {
            b.ToTable("doc_generation_runs");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.CorpusId).HasColumnName("corpus_id");
            b.Property(x => x.SourceVersionId).HasColumnName("source_version_id");
            b.Property(x => x.StagesRequested).HasColumnName("stages_requested").HasMaxLength(512).IsRequired();
            b.Property(x => x.State).HasColumnName("state").HasMaxLength(32).IsRequired();
            b.Property(x => x.MetricsJson).HasColumnName("metrics_json").HasColumnType("jsonb");
            b.Property(x => x.Summary).HasColumnName("summary").HasMaxLength(1024).IsRequired();
            b.Property(x => x.ErrorCode).HasColumnName("error_code").HasMaxLength(128);
            b.Property(x => x.ErrorSummary).HasColumnName("error_summary").HasMaxLength(4000);
            b.Property(x => x.TriggeredBy).HasColumnName("triggered_by");
            b.Property(x => x.StartedAt).HasColumnName("started_at");
            b.Property(x => x.CompletedAt).HasColumnName("completed_at");

            b.HasOne(x => x.Corpus).WithMany().HasForeignKey(x => x.CorpusId).OnDelete(DeleteBehavior.Cascade);
            b.HasIndex(x => new { x.CorpusId, x.StartedAt });
        });

        modelBuilder.Entity<PatternAnalysisRun>(b =>
        {
            b.ToTable("pattern_analysis_runs");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.CorpusId).HasColumnName("corpus_id").IsRequired();
            b.Property(x => x.SourceVersionId).HasColumnName("source_version_id").IsRequired();
            b.Property(x => x.StagesRequested).HasColumnName("stages_requested").HasMaxLength(128).IsRequired();
            b.Property(x => x.State).HasColumnName("state").HasMaxLength(32).IsRequired();
            b.Property(x => x.MetricsJson).HasColumnName("metrics_json").HasColumnType("jsonb");
            b.Property(x => x.Summary).HasColumnName("summary").HasMaxLength(1024).IsRequired();
            b.Property(x => x.ErrorSummary).HasColumnName("error_summary").HasMaxLength(4000);
            b.Property(x => x.TriggeredBy).HasColumnName("triggered_by").HasMaxLength(160);
            b.Property(x => x.StartedAt).HasColumnName("started_at");
            b.Property(x => x.CompletedAt).HasColumnName("completed_at");
            b.Property(x => x.HeartbeatAt).HasColumnName("heartbeat_at");
            b.Property(x => x.CancelRequested).HasColumnName("cancel_requested");
            b.Property(x => x.CheckpointJson).HasColumnName("checkpoint_json").HasColumnType("jsonb");

            b.HasOne(x => x.Corpus).WithMany().HasForeignKey(x => x.CorpusId).OnDelete(DeleteBehavior.Cascade);
            b.HasIndex(x => new { x.CorpusId, x.StartedAt });
        });

        modelBuilder.Entity<PatternCluster>(b =>
        {
            b.ToTable("pattern_clusters");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.PatternAnalysisRunId).HasColumnName("pattern_analysis_run_id").IsRequired();
            b.Property(x => x.CorpusId).HasColumnName("corpus_id").IsRequired();
            b.Property(x => x.ClaimKindSignature).HasColumnName("claim_kind_signature").HasMaxLength(512).IsRequired();
            b.Property(x => x.Label).HasColumnName("label").HasMaxLength(256).IsRequired();
            b.Property(x => x.SuggestedArchetypeName).HasColumnName("suggested_archetype_name").HasMaxLength(128).IsRequired();
            b.Property(x => x.Rationale).HasColumnName("rationale").IsRequired();
            b.Property(x => x.MemberSubroutineIdsJson).HasColumnName("member_subroutine_ids").HasColumnType("jsonb").IsRequired();
            b.Property(x => x.MemberCount).HasColumnName("member_count");
            b.Property(x => x.CreatedAt).HasColumnName("created_at");

            b.HasOne<PatternAnalysisRun>().WithMany()
             .HasForeignKey(x => x.PatternAnalysisRunId).OnDelete(DeleteBehavior.Cascade);
            b.HasIndex(x => x.PatternAnalysisRunId);
            b.HasIndex(x => x.CorpusId);
        });

        modelBuilder.Entity<ArchetypeProposal>(b =>
        {
            b.ToTable("archetype_proposals");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.PatternClusterId).HasColumnName("pattern_cluster_id").IsRequired();
            b.Property(x => x.CorpusId).HasColumnName("corpus_id").IsRequired();
            b.Property(x => x.TargetStack).HasColumnName("target_stack").HasMaxLength(32).IsRequired();
            b.Property(x => x.SourceSchema).HasColumnName("source_schema").HasMaxLength(32).IsRequired();
            b.Property(x => x.ProposedArchetypeId).HasColumnName("proposed_archetype_id").HasMaxLength(128).IsRequired();
            b.Property(x => x.DisplayName).HasColumnName("display_name").HasMaxLength(256).IsRequired();
            b.Property(x => x.Description).HasColumnName("description").IsRequired();
            b.Property(x => x.MatchesJson).HasColumnName("matches_json").HasColumnType("jsonb").IsRequired();
            b.Property(x => x.FilesJson).HasColumnName("files_json").HasColumnType("jsonb").IsRequired();
            b.Property(x => x.State).HasColumnName("state").HasMaxLength(32).IsRequired();
            b.Property(x => x.CompileLog).HasColumnName("compile_log");
            b.Property(x => x.CompileErrorCount).HasColumnName("compile_error_count");
            b.Property(x => x.TestCount).HasColumnName("test_count");
            b.Property(x => x.TestFailureCount).HasColumnName("test_failure_count");
            b.Property(x => x.LlmCallId).HasColumnName("llm_call_id");
            b.Property(x => x.GeneratedBy).HasColumnName("generated_by").HasMaxLength(160);
            b.Property(x => x.ApprovedBy).HasColumnName("approved_by").HasMaxLength(160);
            b.Property(x => x.RejectedReason).HasColumnName("rejected_reason").HasMaxLength(2000);
            b.Property(x => x.CreatedAt).HasColumnName("created_at");
            b.Property(x => x.VerifiedAt).HasColumnName("verified_at");
            b.Property(x => x.DecidedAt).HasColumnName("decided_at");

            b.HasOne<PatternCluster>().WithMany()
             .HasForeignKey(x => x.PatternClusterId).OnDelete(DeleteBehavior.Cascade);
            b.HasIndex(x => x.PatternClusterId);
            b.HasIndex(x => new { x.CorpusId, x.State });
            b.HasIndex(x => x.State);
        });
    }
}
