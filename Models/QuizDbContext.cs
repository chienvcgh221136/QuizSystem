using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace QuizApi.Models
{
    public class QuizDbContext : DbContext
    {
        public QuizDbContext(DbContextOptions<QuizDbContext> options) : base(options)
        {
        }

        public DbSet<QuestionBank> QuestionBank { get; set; }
        public DbSet<Exam> Exams { get; set; }
        public DbSet<ExamQuestion> ExamQuestions { get; set; }
        public DbSet<User> Users { get; set; }
        public DbSet<ExamResult> ExamResults { get; set; }
        public DbSet<UserAnswer> UserAnswers { get; set; }
        public DbSet<ExamSnapshotQuestion> ExamSnapshotQuestions { get; set; }
        public DbSet<ChatMessage> ChatMessages { get; set; }
        public DbSet<TutorConversation> TutorConversations { get; set; }
        public DbSet<Notification> Notifications { get; set; }
        public DbSet<WrongQuestionProgress> WrongQuestionProgress { get; set; }
        public DbSet<RevokedToken> RevokedTokens { get; set; }
        public DbSet<StudentGroup> StudentGroups { get; set; }
        public DbSet<StudentGroupMember> StudentGroupMembers { get; set; }
        public DbSet<ExamAssignment> ExamAssignments { get; set; }
        public DbSet<ExamAssignmentTarget> ExamAssignmentTargets { get; set; }
        public DbSet<ExamAssignmentRecipient> ExamAssignmentRecipients { get; set; }
        public DbSet<ExamAssignmentRecipientHistory> ExamAssignmentRecipientHistory { get; set; }
        public DbSet<ExamResultAssignmentLink> ExamResultAssignmentLinks { get; set; }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            modelBuilder.Entity<User>(entity =>
            {
                entity.ToTable("Users", tb => tb.HasCheckConstraint(
                    "CK_Users_Role",
                    "[Role]='User' OR [Role]='Admin'"));

                entity.HasKey(u => u.UserId);
                entity.Property(u => u.UserId).ValueGeneratedOnAdd();

                entity.Property(u => u.Username)
                    .IsRequired()
                    .HasMaxLength(50)
                    .HasColumnType("varchar(50)");

                entity.Property(u => u.PasswordHash)
                    .IsRequired()
                    .HasMaxLength(255)
                    .HasColumnType("varchar(255)");

                entity.Property(u => u.FullName)
                    .IsRequired()
                    .HasMaxLength(100)
                    .HasColumnType("nvarchar(100)");

                entity.Property(u => u.Email)
                    .HasMaxLength(150)
                    .HasColumnType("nvarchar(150)");

                entity.Property(u => u.Role)
                    .IsRequired()
                    .HasMaxLength(20)
                    .HasColumnType("varchar(20)");

                entity.Property(u => u.IsActive)
                    .IsRequired()
                    .HasColumnType("bit")
                    .HasDefaultValueSql("((1))");

                entity.Property(u => u.CreatedAt)
                    .IsRequired()
                    .HasColumnType("datetime")
                    .HasDefaultValueSql("(getdate())");

                entity.HasIndex(u => u.Username, "UQ_Users_Username")
                    .IsUnique();
            });

            modelBuilder.Entity<QuestionBank>(entity =>
            {
                entity.ToTable("QuestionBank", tb =>
                {
                    tb.HasCheckConstraint(
                        "CK_QuestionBank_Level",
                        "[Level]=N'Cao cấp' OR [Level]=N'Trung cấp' OR [Level]=N'Sơ cấp'");
                    tb.HasCheckConstraint(
                        "CK_QuestionBank_CorrectOption",
                        "[CorrectOption]='D' OR [CorrectOption]='C' OR [CorrectOption]='B' OR [CorrectOption]='A'");
                });

                entity.HasKey(q => q.QuestionId);
                entity.Property(q => q.QuestionId).ValueGeneratedOnAdd();

                entity.Property(q => q.Category)
                    .IsRequired()
                    .HasMaxLength(50)
                    .HasColumnType("nvarchar(50)");

                entity.Property(q => q.Level)
                    .IsRequired()
                    .HasMaxLength(20)
                    .HasColumnType("nvarchar(20)");

                entity.Property(q => q.Content)
                    .IsRequired()
                    .HasColumnType("nvarchar(max)");

                entity.Property(q => q.OptionA)
                    .IsRequired()
                    .HasMaxLength(500)
                    .HasColumnType("nvarchar(500)");

                entity.Property(q => q.OptionB)
                    .IsRequired()
                    .HasMaxLength(500)
                    .HasColumnType("nvarchar(500)");

                entity.Property(q => q.OptionC)
                    .HasMaxLength(500)
                    .HasColumnType("nvarchar(500)");

                entity.Property(q => q.OptionD)
                    .HasMaxLength(500)
                    .HasColumnType("nvarchar(500)");

                entity.Property(q => q.CorrectOption)
                    .IsRequired()
                    .HasMaxLength(1)
                    .IsFixedLength()
                    .HasColumnType("char(1)");

                entity.Property(q => q.Explanation)
                    .HasColumnType("nvarchar(max)");

                entity.Property(q => q.ImageUrl)
                    .HasMaxLength(500)
                    .HasColumnType("nvarchar(500)");

                entity.Property(q => q.ScorePerQuestion)
                    .IsRequired()
                    .HasColumnType("float")
                    .HasDefaultValueSql("((1.0))");

                entity.Property(q => q.IsActive)
                    .IsRequired()
                    .HasColumnType("bit")
                    .HasDefaultValueSql("((1))")
                    .HasSentinel(true);

                entity.Property(q => q.CreatedAt)
                    .IsRequired()
                    .HasColumnType("datetime")
                    .HasDefaultValueSql("(getdate())");

                entity.HasIndex(q => new { q.Category, q.Level }, "IX_QuestionBank_Category_Level");
            });

            modelBuilder.Entity<Exam>(entity =>
            {
                entity.ToTable("Exams", tb =>
                {
                    tb.HasCheckConstraint(
                        "CK_Exams_Status",
                        "[Status]='Archived' OR [Status]='Published' OR [Status]='Draft'");
                    tb.HasCheckConstraint(
                        "CK_Exams_AccessMode",
                        "[AccessMode] IN ('Public', 'Assigned')");
                });

                entity.HasKey(e => e.ExamId);
                entity.Property(e => e.ExamId).ValueGeneratedOnAdd();

                entity.Property(e => e.Title)
                    .IsRequired()
                    .HasMaxLength(255)
                    .HasColumnType("nvarchar(255)");

                entity.Property(e => e.Description)
                    .HasColumnType("nvarchar(max)");

                entity.Property(e => e.Category)
                    .HasMaxLength(50)
                    .HasColumnType("nvarchar(50)");

                entity.Property(e => e.Level)
                    .HasMaxLength(20)
                    .HasColumnType("nvarchar(20)");

                entity.Property(e => e.TimeLimit)
                    .IsRequired()
                    .HasColumnType("int");

                entity.Property(e => e.TotalScore)
                    .IsRequired()
                    .HasColumnType("float");

                entity.Property(e => e.Status)
                    .IsRequired()
                    .HasMaxLength(20)
                    .HasColumnType("varchar(20)")
                    .HasDefaultValueSql("('Draft')");

                entity.Property(e => e.AccessMode)
                    .IsRequired()
                    .HasMaxLength(20)
                    .HasColumnType("varchar(20)")
                    .HasDefaultValueSql("('Public')");

                entity.Property(e => e.CreatedBy)
                    .IsRequired()
                    .HasMaxLength(50)
                    .HasColumnType("varchar(50)");

                entity.Property(e => e.CreatedAt)
                    .IsRequired()
                    .HasColumnType("datetime")
                    .HasDefaultValueSql("(getdate())");

                entity.Property(e => e.ApprovedBy)
                    .HasColumnType("int");

                entity.Property(e => e.ApprovedAt)
                    .HasColumnType("datetime");

                entity.HasOne<User>()
                    .WithMany()
                    .HasForeignKey(e => e.ApprovedBy)
                    .OnDelete(DeleteBehavior.NoAction);

                entity.HasIndex(e => e.Status, "IX_Exams_Status");
            });

            modelBuilder.Entity<ExamQuestion>(entity =>
            {
                entity.ToTable("ExamQuestions");

                entity.HasKey(eq => new { eq.ExamId, eq.QuestionId })
                    .HasName("PK_ExamQuestions");

                entity.Property(eq => eq.OrderIndex)
                    .IsRequired()
                    .HasColumnType("int")
                    .HasDefaultValueSql("((0))");

                entity.HasOne<Exam>()
                    .WithMany()
                    .HasForeignKey(eq => eq.ExamId)
                    .OnDelete(DeleteBehavior.Cascade);

                entity.HasOne<QuestionBank>()
                    .WithMany()
                    .HasForeignKey(eq => eq.QuestionId)
                    .OnDelete(DeleteBehavior.NoAction);
            });

            modelBuilder.Entity<ExamResult>(entity =>
            {
                entity.ToTable("ExamResults", tb =>
                {
                    tb.HasCheckConstraint(
                        "CK_ExamResults_Status",
                        "[Status]='Expired' OR [Status]='Submitted' OR [Status]='In_Progress'");
                    tb.HasCheckConstraint(
                        "CK_ExamResults_SnapshotVersion_Range",
                        "[SnapshotVersion] >= 0");
                    tb.HasCheckConstraint(
                        "CK_ExamResults_ExitCount",
                        "[ExitCount] >= 0");
                });

                entity.HasKey(r => r.ResultId);
                entity.Property(r => r.ResultId).ValueGeneratedOnAdd();

                entity.Property(r => r.ExamId)
                    .IsRequired()
                    .HasColumnType("int");

                entity.Property(r => r.UserId)
                    .IsRequired()
                    .HasColumnType("int");

                entity.Property(r => r.StartTime)
                    .IsRequired()
                    .HasColumnType("datetime")
                    .HasDefaultValueSql("(getdate())");

                entity.Property(r => r.SubmitTime)
                    .HasColumnType("datetime");

                entity.Property(r => r.Score)
                    .HasColumnType("float");

                entity.Property(r => r.Status)
                    .IsRequired()
                    .HasMaxLength(20)
                    .HasColumnType("varchar(20)")
                    .HasDefaultValueSql("('In_Progress')");

                entity.Property(r => r.SnapshotVersion)
                    .IsRequired()
                    .HasColumnType("int")
                    .HasDefaultValueSql("((0))");

                entity.Property(r => r.ScoringVersion)
                    .HasMaxLength(30)
                    .HasColumnType("varchar(30)");

                entity.Property(r => r.TotalQuestions)
                    .HasColumnType("int");

                entity.Property(r => r.CorrectAnswers)
                    .HasColumnType("int");

                entity.Property(r => r.Percentage)
                    .HasColumnType("decimal(5,2)");

                entity.Property(r => r.TimeLimitMinutes)
                    .HasColumnType("int");

                entity.Property(r => r.ExitCount)
                    .IsRequired()
                    .HasColumnType("int")
                    .HasDefaultValueSql("((0))")
                    .HasSentinel(0);

                entity.Property(r => r.AssignmentId)
                    .HasColumnType("int");

                entity.Property(r => r.EffectiveDeadline)
                    .HasColumnType("datetime2");

                entity.HasOne<Exam>()
                    .WithMany()
                    .HasForeignKey(r => r.ExamId)
                    .OnDelete(DeleteBehavior.NoAction);

                entity.HasOne<User>()
                    .WithMany()
                    .HasForeignKey(r => r.UserId)
                    .OnDelete(DeleteBehavior.NoAction);

                entity.HasOne<ExamAssignment>()
                    .WithMany()
                    .HasForeignKey(r => r.AssignmentId)
                    .HasConstraintName("FK_ExamResults_ExamAssignments_AssignmentId")
                    .OnDelete(DeleteBehavior.NoAction);

                entity.HasIndex(r => new { r.UserId, r.ExamId }, "IX_ExamResults_UserId_ExamId");

                entity.HasIndex(r => new { r.UserId, r.ExamId }, "UQ_OneAttempt")
                    .IsUnique();

                entity.HasIndex(r => new { r.Status, r.EffectiveDeadline }, "IX_ExamResults_Status_EffectiveDeadline")
                    .HasFilter("[Status] = 'In_Progress' AND [EffectiveDeadline] IS NOT NULL");

                entity.HasIndex(r => new { r.Status, r.StartTime }, "IX_ExamResults_Status_StartTime")
                    .HasFilter("[Status] = 'In_Progress' AND [EffectiveDeadline] IS NULL");
            });

            modelBuilder.Entity<UserAnswer>(entity =>
            {
                entity.ToTable("UserAnswers", tb => tb.HasCheckConstraint(
                    "CK_UserAnswers_SelectedOption",
                    "[SelectedOption]='D' OR [SelectedOption]='C' OR [SelectedOption]='B' OR [SelectedOption]='A' OR [SelectedOption] IS NULL"));

                entity.HasKey(ua => new { ua.ResultId, ua.QuestionId })
                    .HasName("PK_UserAnswers");

                var answerIdMetadata = entity.Property(ua => ua.AnswerId)
                    .HasColumnType("int")
                    .ValueGeneratedOnAdd()
                    .Metadata;
                answerIdMetadata.SetBeforeSaveBehavior(PropertySaveBehavior.Ignore);
                answerIdMetadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);

                entity.Property(ua => ua.ResultId)
                    .IsRequired()
                    .HasColumnType("int");

                entity.Property(ua => ua.QuestionId)
                    .IsRequired()
                    .HasColumnType("int");

                entity.Property(ua => ua.SelectedOption)
                    .HasMaxLength(1)
                    .IsFixedLength()
                    .HasColumnType("char(1)");

                entity.Property(ua => ua.IsCorrect)
                    .IsRequired()
                    .HasColumnType("bit")
                    .HasDefaultValueSql("((0))")
                    .HasSentinel(false);

                entity.Property(ua => ua.AnsweredAt)
                    .HasColumnType("datetime");

                entity.HasOne<ExamResult>()
                    .WithMany()
                    .HasForeignKey(ua => ua.ResultId)
                    .OnDelete(DeleteBehavior.Cascade);

                // Không tạo FK từ UserAnswers.QuestionId tới QuestionBank để bảo toàn đáp án lịch sử theo Snapshot khi câu hỏi gốc bị sửa/xóa
                entity.HasIndex(ua => ua.ResultId, "IX_UserAnswers_ResultId");
            });

            modelBuilder.Entity<ExamSnapshotQuestion>(entity =>
            {
                entity.ToTable("ExamSnapshotQuestions", tb =>
                {
                    tb.HasCheckConstraint(
                        "CK_ExamSnapshotQuestions_CorrectOption",
                        "[CorrectOption]='D' OR [CorrectOption]='C' OR [CorrectOption]='B' OR [CorrectOption]='A'");
                    tb.HasCheckConstraint(
                        "CK_ExamSnapshotQuestions_QuestionOrder",
                        "[QuestionOrder] > 0");
                });

                entity.HasKey(sq => sq.SnapshotQuestionId)
                    .HasName("PK_ExamSnapshotQuestions");

                entity.Property(sq => sq.SnapshotQuestionId)
                    .HasColumnType("int")
                    .ValueGeneratedOnAdd();

                entity.Property(sq => sq.ResultId)
                    .IsRequired()
                    .HasColumnType("int");

                entity.Property(sq => sq.ExamId)
                    .IsRequired()
                    .HasColumnType("int");

                entity.Property(sq => sq.QuestionId)
                    .IsRequired()
                    .HasColumnType("int");

                entity.Property(sq => sq.QuestionContent)
                    .IsRequired()
                    .HasColumnType("nvarchar(max)");

                entity.Property(sq => sq.OptionA)
                    .IsRequired()
                    .HasMaxLength(500)
                    .HasColumnType("nvarchar(500)");

                entity.Property(sq => sq.OptionB)
                    .IsRequired()
                    .HasMaxLength(500)
                    .HasColumnType("nvarchar(500)");

                entity.Property(sq => sq.OptionC)
                    .HasMaxLength(500)
                    .HasColumnType("nvarchar(500)");

                entity.Property(sq => sq.OptionD)
                    .HasMaxLength(500)
                    .HasColumnType("nvarchar(500)");

                entity.Property(sq => sq.CorrectOption)
                    .IsRequired()
                    .HasMaxLength(1)
                    .IsFixedLength()
                    .HasColumnType("char(1)");

                entity.Property(sq => sq.QuestionOrder)
                    .IsRequired()
                    .HasColumnType("int");

                entity.Property(sq => sq.ImageUrl)
                    .HasMaxLength(500)
                    .HasColumnType("nvarchar(500)");

                entity.Property(sq => sq.Explanation)
                    .HasColumnType("nvarchar(max)");

                entity.Property(sq => sq.SnapshotVersion)
                    .IsRequired()
                    .HasColumnType("int")
                    .HasDefaultValueSql("((1))");

                entity.Property(sq => sq.CreatedAt)
                    .IsRequired()
                    .HasColumnType("datetime2")
                    .HasDefaultValueSql("(getdate())");

                // Cascade theo ExamResult, không tạo FK cứng tới QuestionBank để giữ snapshot khi câu gốc bị xóa
                entity.HasOne<ExamResult>()
                    .WithMany()
                    .HasForeignKey(sq => sq.ResultId)
                    .OnDelete(DeleteBehavior.Cascade);

                entity.HasIndex(sq => sq.ResultId, "IX_ExamSnapshotQuestions_ResultId");

                entity.HasIndex(sq => new { sq.ResultId, sq.QuestionId }, "UQ_ExamSnapshotQuestions_Result_Question")
                    .IsUnique();

                entity.HasIndex(sq => new { sq.ResultId, sq.QuestionOrder }, "UQ_ExamSnapshotQuestions_Result_Order")
                    .IsUnique();
            });

            modelBuilder.Entity<TutorConversation>(entity =>
            {
                entity.ToTable("TutorConversations");
                entity.HasKey(c => c.ConversationId);
                entity.Property(c => c.ConversationId).ValueGeneratedOnAdd();
                entity.Property(c => c.UserId).IsRequired().HasColumnType("int");
                entity.Property(c => c.Title)
                    .IsRequired()
                    .HasMaxLength(160)
                    .HasColumnType("nvarchar(160)")
                    .HasDefaultValueSql("(N'Hội thoại mới')");
                entity.Property(c => c.CreatedAt)
                    .IsRequired()
                    .HasColumnType("datetime2")
                    .HasDefaultValueSql("(getdate())");
                entity.Property(c => c.UpdatedAt)
                    .IsRequired()
                    .HasColumnType("datetime2")
                    .HasDefaultValueSql("(getdate())");

                entity.HasOne<User>()
                    .WithMany()
                    .HasForeignKey(c => c.UserId)
                    .HasConstraintName("FK_TutorConversations_Users_UserId")
                    .OnDelete(DeleteBehavior.NoAction);

                entity.HasIndex(c => new { c.UserId, c.UpdatedAt }, "IX_TutorConversations_UserId_UpdatedAt");
            });

            modelBuilder.Entity<ChatMessage>(entity =>
            {
                entity.ToTable("ChatMessages", tb => tb.HasCheckConstraint(
                    "CK_ChatMessages_Feedback",
                    "[Feedback] IS NULL OR [Feedback] = 1 OR [Feedback] = -1"));
                entity.HasKey(m => m.MessageId);
                entity.Property(m => m.MessageId).ValueGeneratedOnAdd();
                entity.Property(m => m.Username).IsRequired().HasColumnType("nvarchar(max)");
                entity.Property(m => m.UserMessage).IsRequired().HasColumnType("nvarchar(max)");
                entity.Property(m => m.AiResponse).IsRequired().HasColumnType("nvarchar(max)");
                entity.Property(m => m.SentAt).IsRequired().HasColumnType("datetime2").HasDefaultValueSql("(getdate())");
                entity.Property(m => m.Metadata).HasColumnType("nvarchar(max)");
                entity.Property(m => m.ConversationId).HasColumnType("int");
                entity.Property(m => m.Feedback).HasColumnType("smallint");

                entity.HasOne<TutorConversation>()
                    .WithMany()
                    .HasForeignKey(m => m.ConversationId)
                    .HasConstraintName("FK_ChatMessages_TutorConversations_ConversationId")
                    .OnDelete(DeleteBehavior.NoAction);

                entity.HasIndex(m => new { m.ConversationId, m.SentAt, m.MessageId }, "IX_ChatMessages_ConversationId_SentAt")
                    .HasFilter("[ConversationId] IS NOT NULL");
            });

            modelBuilder.Entity<Notification>(entity =>
            {
                entity.ToTable("Notifications");
                entity.HasKey(n => n.NotificationId);
                entity.Property(n => n.NotificationId).ValueGeneratedOnAdd();
                entity.Property(n => n.Title).IsRequired().HasColumnType("nvarchar(max)");
                entity.Property(n => n.Message).IsRequired().HasColumnType("nvarchar(max)");
                entity.Property(n => n.Type).IsRequired().HasMaxLength(50).HasColumnType("nvarchar(50)").HasDefaultValueSql("('Exam')");
                entity.Property(n => n.TargetId).HasColumnType("int");
                entity.Property(n => n.AssignmentId).HasColumnType("int");
                entity.Property(n => n.IsRead).IsRequired().HasColumnType("bit").HasDefaultValueSql("((0))").HasSentinel(false);
                entity.Property(n => n.CreatedAt).IsRequired().HasColumnType("datetime2").HasDefaultValueSql("(getdate())");
                entity.Property(n => n.UserId).HasColumnType("int");

                entity.HasOne<ExamAssignment>()
                    .WithMany()
                    .HasForeignKey(n => n.AssignmentId)
                    .HasConstraintName("FK_Notifications_ExamAssignments_AssignmentId")
                    .OnDelete(DeleteBehavior.NoAction);

                entity.HasIndex(n => new { n.UserId, n.AssignmentId }, "IX_Notifications_UserId_AssignmentId")
                    .HasFilter("[AssignmentId] IS NOT NULL");
            });

            modelBuilder.Entity<WrongQuestionProgress>(entity =>
            {
                entity.ToTable("WrongQuestionProgress", tb =>
                {
                    tb.HasCheckConstraint(
                        "CK_WrongQuestionProgress_AttemptCount",
                        "[AttemptCount] >= (0)");
                    tb.HasCheckConstraint(
                        "CK_WrongQuestionProgress_DismissRequiresMastered",
                        "[IsDismissed] = (0) OR [IsMastered] = (1)");
                });

                entity.HasKey(p => p.ProgressId)
                    .HasName("PK_WrongQuestionProgress");
                entity.Property(p => p.ProgressId)
                    .HasColumnType("int")
                    .ValueGeneratedOnAdd();

                entity.Property(p => p.UserId)
                    .IsRequired()
                    .HasColumnType("int");

                entity.Property(p => p.QuestionId)
                    .IsRequired()
                    .HasColumnType("int");

                entity.Property(p => p.IsMastered)
                    .IsRequired()
                    .HasColumnType("bit")
                    .HasDefaultValueSql("((0))")
                    .HasSentinel(false);

                entity.Property(p => p.IsDismissed)
                    .IsRequired()
                    .HasColumnType("bit")
                    .HasDefaultValueSql("((0))")
                    .HasSentinel(false);

                entity.Property(p => p.LastMissedResultId)
                    .HasColumnType("int");

                entity.Property(p => p.LastMissedAt)
                    .HasColumnType("datetime2");

                entity.Property(p => p.MasteredAt)
                    .HasColumnType("datetime2");

                entity.Property(p => p.DismissedAt)
                    .HasColumnType("datetime2");

                entity.Property(p => p.LastAttemptAt)
                    .HasColumnType("datetime2");

                entity.Property(p => p.AttemptCount)
                    .IsRequired()
                    .HasColumnType("int")
                    .HasDefaultValueSql("((0))")
                    .HasSentinel(0);

                entity.HasOne<User>()
                    .WithMany()
                    .HasForeignKey(p => p.UserId)
                    .HasConstraintName("FK_WrongQuestionProgress_Users_UserId")
                    .OnDelete(DeleteBehavior.NoAction);

                entity.HasIndex(p => new { p.UserId, p.QuestionId }, "UQ_WrongQuestionProgress_User_Question")
                    .IsUnique();

                entity.HasIndex(p => new { p.UserId, p.IsMastered, p.IsDismissed }, "IX_WrongQuestionProgress_User_Mastered_Dismissed");
            });

            modelBuilder.Entity<RevokedToken>(entity =>
            {
                entity.ToTable("RevokedTokens");

                entity.HasKey(t => t.Id)
                    .HasName("PK_RevokedTokens");
                entity.Property(t => t.Id)
                    .HasColumnType("int")
                    .ValueGeneratedOnAdd();

                entity.Property(t => t.Jti)
                    .IsRequired()
                    .HasMaxLength(128)
                    .HasColumnType("nvarchar(128)");

                entity.Property(t => t.UserId)
                    .HasColumnType("int");

                entity.Property(t => t.RevokedAtUtc)
                    .IsRequired()
                    .HasColumnType("datetime2")
                    .HasDefaultValueSql("(sysutcdatetime())");

                entity.Property(t => t.ExpiresAtUtc)
                    .IsRequired()
                    .HasColumnType("datetime2");

                entity.HasIndex(t => t.Jti, "UQ_RevokedTokens_Jti")
                    .IsUnique();

                entity.HasIndex(t => t.ExpiresAtUtc, "IX_RevokedTokens_ExpiresAtUtc");
            });

            modelBuilder.Entity<StudentGroup>(entity =>
            {
                entity.ToTable("StudentGroups", tb =>
                {
                    tb.HasCheckConstraint(
                        "CK_StudentGroups_ActiveDeletedState",
                        "([IsActive] = 1 AND [DeletedAt] IS NULL) OR ([IsActive] = 0 AND [DeletedAt] IS NOT NULL)");
                });

                entity.HasKey(g => g.GroupId).HasName("PK_StudentGroups");
                entity.Property(g => g.GroupId).HasColumnType("int").ValueGeneratedOnAdd();

                entity.Property(g => g.Name).IsRequired().HasMaxLength(120).HasColumnType("nvarchar(120)");
                entity.Property(g => g.NormalizedName).IsRequired().HasMaxLength(120).HasColumnType("nvarchar(120)");
                entity.Property(g => g.Description).HasMaxLength(500).HasColumnType("nvarchar(500)");
                entity.Property(g => g.IsActive).IsRequired().HasColumnType("bit").HasDefaultValueSql("((1))").HasSentinel(true);
                entity.Property(g => g.CreatedBy).IsRequired().HasColumnType("int");
                entity.Property(g => g.CreatedAt).IsRequired().HasColumnType("datetime2");
                entity.Property(g => g.UpdatedAt).HasColumnType("datetime2");
                entity.Property(g => g.DeletedBy).HasColumnType("int");
                entity.Property(g => g.DeletedAt).HasColumnType("datetime2");

                entity.HasOne<User>()
                    .WithMany()
                    .HasForeignKey(g => g.CreatedBy)
                    .HasConstraintName("FK_StudentGroups_Users_CreatedBy")
                    .OnDelete(DeleteBehavior.NoAction);

                entity.HasOne<User>()
                    .WithMany()
                    .HasForeignKey(g => g.DeletedBy)
                    .HasConstraintName("FK_StudentGroups_Users_DeletedBy")
                    .OnDelete(DeleteBehavior.NoAction);

                entity.HasIndex(g => g.NormalizedName, "UQ_StudentGroups_NormalizedName_Active")
                    .IsUnique()
                    .HasFilter("[IsActive] = 1");
            });

            modelBuilder.Entity<StudentGroupMember>(entity =>
            {
                entity.ToTable("StudentGroupMembers", tb =>
                {
                    tb.HasCheckConstraint(
                        "CK_StudentGroupMembers_ActiveRemovedState",
                        "([IsActive] = 1 AND [RemovedAt] IS NULL) OR ([IsActive] = 0 AND [RemovedAt] IS NOT NULL)");
                });

                entity.HasKey(m => m.MemberId).HasName("PK_StudentGroupMembers");
                entity.Property(m => m.MemberId).HasColumnType("int").ValueGeneratedOnAdd();

                entity.Property(m => m.GroupId).IsRequired().HasColumnType("int");
                entity.Property(m => m.UserId).IsRequired().HasColumnType("int");
                entity.Property(m => m.IsActive).IsRequired().HasColumnType("bit").HasDefaultValueSql("((1))").HasSentinel(true);
                entity.Property(m => m.AddedBy).HasColumnType("int");
                entity.Property(m => m.AddedAt).IsRequired().HasColumnType("datetime2");
                entity.Property(m => m.RemovedBy).HasColumnType("int");
                entity.Property(m => m.RemovedAt).HasColumnType("datetime2");

                entity.HasOne<StudentGroup>()
                    .WithMany()
                    .HasForeignKey(m => m.GroupId)
                    .HasConstraintName("FK_StudentGroupMembers_StudentGroups_GroupId")
                    .OnDelete(DeleteBehavior.NoAction);

                entity.HasOne<User>()
                    .WithMany()
                    .HasForeignKey(m => m.UserId)
                    .HasConstraintName("FK_StudentGroupMembers_Users_UserId")
                    .OnDelete(DeleteBehavior.NoAction);

                entity.HasOne<User>()
                    .WithMany()
                    .HasForeignKey(m => m.AddedBy)
                    .HasConstraintName("FK_StudentGroupMembers_Users_AddedBy")
                    .OnDelete(DeleteBehavior.NoAction);

                entity.HasOne<User>()
                    .WithMany()
                    .HasForeignKey(m => m.RemovedBy)
                    .HasConstraintName("FK_StudentGroupMembers_Users_RemovedBy")
                    .OnDelete(DeleteBehavior.NoAction);

                entity.HasIndex(m => new { m.GroupId, m.UserId }, "UQ_StudentGroupMembers_Group_User_Active")
                    .IsUnique()
                    .HasFilter("[IsActive] = 1");

                entity.HasIndex(m => new { m.GroupId, m.IsActive }, "IX_StudentGroupMembers_GroupId_IsActive");
                entity.HasIndex(m => new { m.UserId, m.IsActive }, "IX_StudentGroupMembers_UserId_IsActive");
            });

            modelBuilder.Entity<ExamAssignment>(entity =>
            {
                entity.ToTable("ExamAssignments", tb =>
                {
                    tb.HasCheckConstraint(
                        "CK_ExamAssignments_DueAfterOpen",
                        "[OpenAt] IS NULL OR [DueAt] IS NULL OR [DueAt] > [OpenAt]");
                    tb.HasCheckConstraint(
                        "CK_ExamAssignments_ActiveCancelledState",
                        "([IsActive] = 1 AND [CancelledAt] IS NULL) OR ([IsActive] = 0 AND [CancelledAt] IS NOT NULL)");
                });

                entity.HasKey(a => a.AssignmentId).HasName("PK_ExamAssignments");
                entity.Property(a => a.AssignmentId).HasColumnType("int").ValueGeneratedOnAdd();

                entity.Property(a => a.ExamId).IsRequired().HasColumnType("int");
                entity.Property(a => a.Title).HasMaxLength(200).HasColumnType("nvarchar(200)");
                entity.Property(a => a.OpenAt).HasColumnType("datetime2");
                entity.Property(a => a.DueAt).HasColumnType("datetime2");
                entity.Property(a => a.IsActive).IsRequired().HasColumnType("bit").HasDefaultValueSql("((1))").HasSentinel(true);
                entity.Property(a => a.CreatedBy).IsRequired().HasColumnType("int");
                entity.Property(a => a.CreatedAt).IsRequired().HasColumnType("datetime2");
                entity.Property(a => a.UpdatedAt).HasColumnType("datetime2");
                entity.Property(a => a.CancelledBy).HasColumnType("int");
                entity.Property(a => a.CancelledAt).HasColumnType("datetime2");

                entity.HasOne<Exam>()
                    .WithMany()
                    .HasForeignKey(a => a.ExamId)
                    .HasConstraintName("FK_ExamAssignments_Exams_ExamId")
                    .OnDelete(DeleteBehavior.NoAction);

                entity.HasOne<User>()
                    .WithMany()
                    .HasForeignKey(a => a.CreatedBy)
                    .HasConstraintName("FK_ExamAssignments_Users_CreatedBy")
                    .OnDelete(DeleteBehavior.NoAction);

                entity.HasOne<User>()
                    .WithMany()
                    .HasForeignKey(a => a.CancelledBy)
                    .HasConstraintName("FK_ExamAssignments_Users_CancelledBy")
                    .OnDelete(DeleteBehavior.NoAction);

                entity.HasIndex(a => new { a.ExamId, a.IsActive }, "IX_ExamAssignments_ExamId_IsActive");
            });

            modelBuilder.Entity<ExamAssignmentTarget>(entity =>
            {
                entity.ToTable("ExamAssignmentTargets", tb =>
                {
                    tb.HasCheckConstraint(
                        "CK_ExamAssignmentTargets_TargetType",
                        "[TargetType] IN ('Group', 'User')");
                    tb.HasCheckConstraint(
                        "CK_ExamAssignmentTargets_TargetRef",
                        "([TargetType] = 'Group' AND [GroupId] IS NOT NULL AND [UserId] IS NULL) OR ([TargetType] = 'User' AND [UserId] IS NOT NULL AND [GroupId] IS NULL)");
                });

                entity.HasKey(t => t.TargetId).HasName("PK_ExamAssignmentTargets");
                entity.Property(t => t.TargetId).HasColumnType("int").ValueGeneratedOnAdd();

                entity.Property(t => t.AssignmentId).IsRequired().HasColumnType("int");
                entity.Property(t => t.TargetType).IsRequired().HasMaxLength(20).HasColumnType("varchar(20)");
                entity.Property(t => t.GroupId).HasColumnType("int");
                entity.Property(t => t.UserId).HasColumnType("int");

                entity.HasOne<ExamAssignment>()
                    .WithMany()
                    .HasForeignKey(t => t.AssignmentId)
                    .HasConstraintName("FK_ExamAssignmentTargets_ExamAssignments_AssignmentId")
                    .OnDelete(DeleteBehavior.Cascade);

                entity.HasOne<StudentGroup>()
                    .WithMany()
                    .HasForeignKey(t => t.GroupId)
                    .HasConstraintName("FK_ExamAssignmentTargets_StudentGroups_GroupId")
                    .OnDelete(DeleteBehavior.NoAction);

                entity.HasOne<User>()
                    .WithMany()
                    .HasForeignKey(t => t.UserId)
                    .HasConstraintName("FK_ExamAssignmentTargets_Users_UserId")
                    .OnDelete(DeleteBehavior.NoAction);

                entity.HasIndex(t => new { t.AssignmentId, t.GroupId }, "UQ_ExamAssignmentTargets_Assignment_Group")
                    .IsUnique()
                    .HasFilter("[GroupId] IS NOT NULL");

                entity.HasIndex(t => new { t.AssignmentId, t.UserId }, "UQ_ExamAssignmentTargets_Assignment_User")
                    .IsUnique()
                    .HasFilter("[UserId] IS NOT NULL");

                entity.HasIndex(t => new { t.AssignmentId, t.TargetType }, "IX_ExamAssignmentTargets_AssignmentId_TargetType");

                entity.HasIndex(t => new { t.GroupId, t.AssignmentId }, "IX_ExamAssignmentTargets_GroupId_AssignmentId")
                    .HasFilter("[GroupId] IS NOT NULL");

                entity.HasIndex(t => new { t.UserId, t.AssignmentId }, "IX_ExamAssignmentTargets_UserId_AssignmentId")
                    .HasFilter("[UserId] IS NOT NULL");
            });

            modelBuilder.Entity<ExamAssignmentRecipient>(entity =>
            {
                entity.ToTable("ExamAssignmentRecipients", tb =>
                {
                    tb.HasCheckConstraint(
                        "CK_ExamAssignmentRecipients_SourceType",
                        "[SourceType] IN ('Group', 'Direct', 'Both')");
                    tb.HasCheckConstraint(
                        "CK_ExamAssignmentRecipients_ActiveRevokedState",
                        "([IsActive] = 1 AND [RevokedAt] IS NULL) OR ([IsActive] = 0 AND [RevokedAt] IS NOT NULL)");
                });

                entity.HasKey(r => r.RecipientId).HasName("PK_ExamAssignmentRecipients");
                entity.Property(r => r.RecipientId).HasColumnType("int").ValueGeneratedOnAdd();

                entity.Property(r => r.AssignmentId).IsRequired().HasColumnType("int");
                entity.Property(r => r.UserId).IsRequired().HasColumnType("int");
                entity.Property(r => r.SourceType).IsRequired().HasMaxLength(20).HasColumnType("varchar(20)");
                entity.Property(r => r.IsActive).IsRequired().HasColumnType("bit").HasDefaultValueSql("((1))").HasSentinel(true);
                entity.Property(r => r.GrantedAt).IsRequired().HasColumnType("datetime2");
                entity.Property(r => r.RevokedAt).HasColumnType("datetime2");
                entity.Property(r => r.RevokedReason).HasMaxLength(200).HasColumnType("nvarchar(200)");

                entity.HasOne<ExamAssignment>()
                    .WithMany()
                    .HasForeignKey(r => r.AssignmentId)
                    .HasConstraintName("FK_ExamAssignmentRecipients_ExamAssignments_AssignmentId")
                    .OnDelete(DeleteBehavior.NoAction);

                entity.HasOne<User>()
                    .WithMany()
                    .HasForeignKey(r => r.UserId)
                    .HasConstraintName("FK_ExamAssignmentRecipients_Users_UserId")
                    .OnDelete(DeleteBehavior.NoAction);

                entity.HasIndex(r => new { r.AssignmentId, r.UserId }, "UQ_ExamAssignmentRecipients_Assignment_User")
                    .IsUnique();

                entity.HasIndex(r => new { r.UserId, r.IsActive, r.AssignmentId }, "IX_ExamAssignmentRecipients_UserId_IsActive_AssignmentId");
                entity.HasIndex(r => new { r.AssignmentId, r.IsActive }, "IX_ExamAssignmentRecipients_AssignmentId_IsActive");
            });

            modelBuilder.Entity<ExamAssignmentRecipientHistory>(entity =>
            {
                entity.ToTable("ExamAssignmentRecipientHistory", tb =>
                {
                    tb.HasCheckConstraint(
                        "CK_ExamAssignmentRecipientHistory_Action",
                        "[Action] IN ('Granted', 'Revoked', 'SourceChanged')");
                    tb.HasCheckConstraint(
                        "CK_ExamAssignmentRecipientHistory_PreviousSourceType",
                        "[PreviousSourceType] IS NULL OR [PreviousSourceType] IN ('Group', 'Direct', 'Both')");
                    tb.HasCheckConstraint(
                        "CK_ExamAssignmentRecipientHistory_NewSourceType",
                        "[NewSourceType] IS NULL OR [NewSourceType] IN ('Group', 'Direct', 'Both')");
                });

                entity.HasKey(h => h.HistoryId).HasName("PK_ExamAssignmentRecipientHistory");
                entity.Property(h => h.HistoryId).HasColumnType("int").ValueGeneratedOnAdd();

                entity.Property(h => h.RecipientId).IsRequired().HasColumnType("int");
                entity.Property(h => h.Action).IsRequired().HasMaxLength(20).HasColumnType("varchar(20)");
                entity.Property(h => h.PreviousSourceType).HasMaxLength(20).HasColumnType("varchar(20)");
                entity.Property(h => h.NewSourceType).HasMaxLength(20).HasColumnType("varchar(20)");
                entity.Property(h => h.Reason).HasMaxLength(200).HasColumnType("nvarchar(200)");
                entity.Property(h => h.ChangedBy).HasColumnType("int");
                entity.Property(h => h.ChangedAt).IsRequired().HasColumnType("datetime2");

                entity.HasOne<ExamAssignmentRecipient>()
                    .WithMany()
                    .HasForeignKey(h => h.RecipientId)
                    .HasConstraintName("FK_ExamAssignmentRecipientHistory_Recipients_RecipientId")
                    .OnDelete(DeleteBehavior.NoAction);

                entity.HasOne<User>()
                    .WithMany()
                    .HasForeignKey(h => h.ChangedBy)
                    .HasConstraintName("FK_ExamAssignmentRecipientHistory_Users_ChangedBy")
                    .OnDelete(DeleteBehavior.NoAction);

                entity.HasIndex(h => new { h.RecipientId, h.ChangedAt }, "IX_ExamAssignmentRecipientHistory_RecipientId_ChangedAt");
            });

            modelBuilder.Entity<ExamResultAssignmentLink>(entity =>
            {
                entity.ToTable("ExamResultAssignmentLinks");

                entity.HasKey(l => l.LinkId).HasName("PK_ExamResultAssignmentLinks");
                entity.Property(l => l.LinkId).HasColumnType("int").ValueGeneratedOnAdd();

                entity.Property(l => l.ResultId).IsRequired().HasColumnType("int");
                entity.Property(l => l.AssignmentId).IsRequired().HasColumnType("int");
                entity.Property(l => l.CreatedAt).IsRequired().HasColumnType("datetime2");

                entity.HasOne<ExamResult>()
                    .WithMany()
                    .HasForeignKey(l => l.ResultId)
                    .HasConstraintName("FK_ExamResultAssignmentLinks_ExamResults_ResultId")
                    .OnDelete(DeleteBehavior.NoAction);

                entity.HasOne<ExamAssignment>()
                    .WithMany()
                    .HasForeignKey(l => l.AssignmentId)
                    .HasConstraintName("FK_ExamResultAssignmentLinks_ExamAssignments_AssignmentId")
                    .OnDelete(DeleteBehavior.NoAction);

                entity.HasIndex(l => new { l.ResultId, l.AssignmentId }, "UQ_ExamResultAssignmentLinks_Result_Assignment")
                    .IsUnique();

                entity.HasIndex(l => new { l.AssignmentId, l.ResultId }, "IX_ExamResultAssignmentLinks_AssignmentId_ResultId");
            });
        }
    }
}
