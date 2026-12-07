using QuizApi.Controllers;
using Xunit;

namespace QuizApi.Tests
{
    public class ChatbotCategoryTests
    {
        [Theory]
        [InlineData("Tạo đề ASP.NET CORE")]
        [InlineData("Tạo đề ASP.NET Core 15 câu trung cấp")]
        [InlineData("Soạn đề aspnet nâng cao")]
        [InlineData("Tạo đề asp net core")]
        public void ParseExamIntentLocally_AspNetCore_ResolvesToAspNetCore(string prompt)
        {
            var (category, _, _) = ChatbotController.ParseExamIntentLocally(prompt);
            Assert.Equal("ASP.NET Core", category);
        }

        [Theory]
        [InlineData("Tạo đề .NET Core 10 câu")]
        [InlineData("Tạo đề dotnet cơ bản")]
        public void ParseExamIntentLocally_DotNetCore_StillResolvesToDotNetCore(string prompt)
        {
            var (category, _, _) = ChatbotController.ParseExamIntentLocally(prompt);
            Assert.Equal(".NET Core", category);
        }

        [Theory]
        [InlineData("Tạo đề SQL")]
        [InlineData("Tạo đề SQL Server 10 câu")]
        [InlineData("Tạo đề T-SQL nâng cao")]
        [InlineData("Soạn đề database cơ bản")]
        public void ParseExamIntentLocally_SqlAliases_ResolveToSql(string prompt)
        {
            var (category, _, _) = ChatbotController.ParseExamIntentLocally(prompt);
            Assert.Equal("SQL", category);
        }

        [Theory]
        [InlineData("Xin chào")]
        [InlineData("Tạo đề chung 10 câu")]
        [InlineData("Làm bài kiểm tra lập trình")]
        public void ParseExamIntentLocally_UnmatchedPrompts_ReturnEmptyCategory(string prompt)
        {
            var (category, _, _) = ChatbotController.ParseExamIntentLocally(prompt);
            Assert.Equal(string.Empty, category);
        }

        [Fact]
        public void IsCategoryMatch_CanonicalAndNonMatchCases()
        {
            Assert.True(ChatbotController.IsCategoryMatch("SQL", "SQL Server"));
            Assert.True(ChatbotController.IsCategoryMatch("SQL", "t-sql"));
            Assert.True(ChatbotController.IsCategoryMatch("SQL", "sql"));
            Assert.True(ChatbotController.IsCategoryMatch("ASP.NET Core", "asp.net core"));
            Assert.False(ChatbotController.IsCategoryMatch("ASP.NET Core", ".NET Core"));
            Assert.False(ChatbotController.IsCategoryMatch("C#", "SQL"));
            Assert.False(ChatbotController.IsCategoryMatch("IT", "C#"));
        }
    }
}
