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
        public DbSet<Notification> Notifications { get; set; }
        public DbSet<WrongQuestionProgress> WrongQuestionProgress { get; set; }
        public DbSet<RevokedToken> RevokedTokens { get; set; }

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
                entity.ToTable("Exams", tb => tb.HasCheckConstraint(
                    "CK_Exams_Status",
                    "[Status]='Archived' OR [Status]='Published' OR [Status]='Draft'"));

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

                entity.HasOne<Exam>()
                    .WithMany()
                    .HasForeignKey(r => r.ExamId)
                    .OnDelete(DeleteBehavior.NoAction);

                entity.HasOne<User>()
                    .WithMany()
                    .HasForeignKey(r => r.UserId)
                    .OnDelete(DeleteBehavior.NoAction);

                entity.HasIndex(r => new { r.UserId, r.ExamId }, "IX_ExamResults_UserId_ExamId");

                entity.HasIndex(r => new { r.UserId, r.ExamId }, "UQ_OneAttempt")
                    .IsUnique();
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

            modelBuilder.Entity<ChatMessage>(entity =>
            {
                entity.ToTable("ChatMessages");
                entity.HasKey(m => m.MessageId);
                entity.Property(m => m.MessageId).ValueGeneratedOnAdd();
                entity.Property(m => m.Username).IsRequired().HasColumnType("nvarchar(max)");
                entity.Property(m => m.UserMessage).IsRequired().HasColumnType("nvarchar(max)");
                entity.Property(m => m.AiResponse).IsRequired().HasColumnType("nvarchar(max)");
                entity.Property(m => m.SentAt).IsRequired().HasColumnType("datetime2").HasDefaultValueSql("(getdate())");
                entity.Property(m => m.Metadata).HasColumnType("nvarchar(max)");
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
                entity.Property(n => n.IsRead).IsRequired().HasColumnType("bit").HasDefaultValueSql("((0))").HasSentinel(false);
                entity.Property(n => n.CreatedAt).IsRequired().HasColumnType("datetime2").HasDefaultValueSql("(getdate())");
                entity.Property(n => n.UserId).HasColumnType("int");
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
        }
    }
}
