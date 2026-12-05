using MineLauncher.Core.Services;

namespace MineLauncher.Core.Tests;

/// <summary>
/// Regression tests for the authlib-injector argument handling. CmlLib 4.1.0 emits ExtraJvmArguments after
/// -cp; once it (or we) change that order, these tests must still pass.
/// </summary>
public sealed class JavaAgentArgumentsTests
{
    private const string Agent = "-javaagent:C:\\MineLauncher\\libraries\\ely\\authlib-injector-1.5.2.jar=ely.by";

    [Fact]
    public void AgentAlreadyFirst_ArgumentsUnchanged()
    {
        var input = $"{Agent} -Xmx2048m -cp C:\\libs\\* net.minecraft.client.main.Main --username U";

        var (result, isPresent) = MinecraftLaunchService.MoveJavaAgentToFront(input);

        Assert.True(isPresent);
        Assert.Equal(input, result);
        Assert.True(MinecraftLaunchService.IsJavaAgentFirst(result));
    }

    [Fact]
    public void AgentAfterClassPath_MovedToFront()
    {
        var input = "-XX:HeapDumpPath=x -cp C:\\libs\\* -javaagent:C:\\ely\\authlib-injector-1.5.2.jar=ely.by -Xmx2048m net.minecraft.client.main.Main";

        var (result, isPresent) = MinecraftLaunchService.MoveJavaAgentToFront(input);

        Assert.True(isPresent);
        Assert.True(MinecraftLaunchService.IsJavaAgentFirst(result));
        Assert.StartsWith("-javaagent:C:\\ely\\authlib-injector-1.5.2.jar=ely.by", result);
        Assert.True(result.IndexOf("-cp", StringComparison.Ordinal) > 0);

        // Nothing from the original line may be lost.
        foreach (var token in new[] { "-XX:HeapDumpPath=x", "-Xmx2048m", "net.minecraft.client.main.Main" })
            Assert.Contains(token, result);
    }

    [Fact]
    public void NoAgent_ReportsAbsenceAndLeavesArgumentsIntact()
    {
        var input = "-Xmx2048m -cp C:\\libs\\* net.minecraft.client.main.Main";

        var (result, isPresent) = MinecraftLaunchService.MoveJavaAgentToFront(input);

        Assert.False(isPresent);
        Assert.Equal(input, result);
        Assert.False(MinecraftLaunchService.IsJavaAgentFirst(result));
    }

    [Fact]
    public void QuotedPathWithSpaces_QuotesPreserved()
    {
        var input = "-cp C:\\libs\\* \"-javaagent:C:\\Program Files\\ely\\authlib-injector-1.5.2.jar=ely.by\" -Xmx2048m Main";

        var (result, isPresent) = MinecraftLaunchService.MoveJavaAgentToFront(input);

        Assert.True(isPresent);
        Assert.StartsWith("\"-javaagent:C:\\Program Files\\ely\\authlib-injector-1.5.2.jar=ely.by\"", result);
        Assert.True(MinecraftLaunchService.IsJavaAgentFirst(result));
        Assert.Contains("\\*", result);
    }

    [Fact]
    public void EscapedAndDoubledQuotes_DoNotSplitTokens()
    {
        var input = "-Dfoo=\"a \\\"b\\\" c\" -cp C:\\libs\\* -javaagent:C:\\ely\\authlib-injector-1.5.2.jar=ely.by -Dbar=\"x\"\"y\" Main";

        var tokens = MinecraftLaunchService.Tokenize(input);

        Assert.Equal(6, tokens.Count);
        Assert.Equal("-Dfoo=\"a \\\"b\\\" c\"", tokens[0].Text);

        var (result, isPresent) = MinecraftLaunchService.MoveJavaAgentToFront(input);
        Assert.True(isPresent);
        Assert.True(MinecraftLaunchService.IsJavaAgentFirst(result));
        Assert.Contains("-Dfoo=\"a \\\"b\\\" c\"", result);
        Assert.Contains("-Dbar=\"x\"\"y\"", result);
    }

    [Fact]
    public void MultipleAgents_OnlyAuthlibMoved_ForeignAgentStays()
    {
        const string foreign = "-javaagent:C:\\another\\agent.jar-1.0.jar";
        var input = $"{foreign} -cp C:\\libs\\* -javaagent:C:\\ely\\authlib-injector-1.5.2.jar=ely.by -Xmx2048m Main";

        var (result, isPresent) = MinecraftLaunchService.MoveJavaAgentToFront(input);

        // Only the authlib agent is moved; the foreign agent keeps its position relative to the rest.
        Assert.Equal("-javaagent:C:\\ely\\authlib-injector-1.5.2.jar=ely.by " + foreign + " -cp C:\\libs\\* -Xmx2048m Main", result);
        Assert.True(isPresent);
        Assert.True(MinecraftLaunchService.IsJavaAgentFirst(result));
        Assert.Equal("-javaagent:C:\\ely\\authlib-injector-1.5.2.jar=ely.by", MinecraftLaunchService.Tokenize(result)[0].Text);
    }

    [Fact]
    public void JavaExecutablePrefix_KeptInFront_AgentStaysSecond()
    {
        const string input = "java -cp libs/* -javaagent:C:\\ely\\authlib-injector-1.5.2.jar=ely.by Main";

        var (result, isPresent) = MinecraftLaunchService.MoveJavaAgentToFront(input);

        Assert.True(isPresent);
        // The "java" executable token stays in front; the agent follows it, still before -cp.
        Assert.Equal("java -javaagent:C:\\ely\\authlib-injector-1.5.2.jar=ely.by -cp libs/* Main", result);
        Assert.True(MinecraftLaunchService.IsJavaAgentFirst(result));
    }

    [Fact]
    public void BareJavaPrefix_IsSkippedByTheFirstCheck()
    {
        const string input = "java -javaagent:C:\\ely\\authlib-injector-1.5.2.jar=ely.by -cp libs/* Main";

        var (result, isPresent) = MinecraftLaunchService.MoveJavaAgentToFront(input);

        Assert.True(isPresent);
        Assert.Equal(input, result);
        Assert.True(MinecraftLaunchService.IsJavaAgentFirst(result));
    }

    [Fact]
    public void ForeignAgentOnly_IsNotTreatedAsAuthlib()
    {
        var input = "-javaagent:C:\\another\\mixin-agent.jar -cp C:\\libs\\* Main";

        var (result, isPresent) = MinecraftLaunchService.MoveJavaAgentToFront(input);

        Assert.False(isPresent);
        Assert.Equal(input, result);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void EmptyArguments_NoThrow(string input)
    {
        var (result, isPresent) = MinecraftLaunchService.MoveJavaAgentToFront(input);

        Assert.False(isPresent);
        Assert.Equal(input, result);
        Assert.False(MinecraftLaunchService.IsJavaAgentFirst(input));
    }

    [Fact]
    public void AgentPathWithForwardSlashes_Detected()
    {
        var input = "-cp C:/libs/* -javaagent:C:/ely/libraries/authlib-injector-1.5.2.jar=ely.by Main";

        var (result, isPresent) = MinecraftLaunchService.MoveJavaAgentToFront(input);

        Assert.True(isPresent);
        Assert.True(MinecraftLaunchService.IsJavaAgentFirst(result));
    }
}
