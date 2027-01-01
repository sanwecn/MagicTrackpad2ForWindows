using AmtPtpControlPanel.WinUI3;
using Xunit;

namespace AmtPtpControlPanel.WinUI3.Tests
{
    public sealed class UnsavedChangesGuardTests
    {
        [Fact]
        public void EvaluateCloseRequest_CleanAndIdle_AllowsClose()
        {
            var guard = new UnsavedChangesGuard();

            CloseRequestDecision decision = guard.EvaluateCloseRequest(isDirty: false, isApplying: false);

            Assert.Equal(CloseRequestDecision.AllowClose, decision);
            Assert.False(guard.IsPromptActive);
            Assert.False(guard.IsProgrammaticCloseApproved);
        }

        [Fact]
        public void EvaluateCloseRequest_DirtyAndIdle_PromptsUserAndDeduplicatesReentry()
        {
            var guard = new UnsavedChangesGuard();

            Assert.Equal(
                CloseRequestDecision.PromptUser,
                guard.EvaluateCloseRequest(isDirty: true, isApplying: false));
            Assert.True(guard.IsPromptActive);

            // Repeated close requests while the prompt is open must be ignored.
            Assert.Equal(
                CloseRequestDecision.IgnoreReentry,
                guard.EvaluateCloseRequest(isDirty: true, isApplying: false));
            Assert.Equal(
                CloseRequestDecision.IgnoreReentry,
                guard.EvaluateCloseRequest(isDirty: false, isApplying: true));
        }

        [Fact]
        public void EvaluateCloseRequest_Applying_BlocksCloseAndDeduplicatesReentry()
        {
            var guard = new UnsavedChangesGuard();

            Assert.Equal(
                CloseRequestDecision.BlockWhileApplying,
                guard.EvaluateCloseRequest(isDirty: true, isApplying: true));
            Assert.True(guard.IsPromptActive);

            Assert.Equal(
                CloseRequestDecision.IgnoreReentry,
                guard.EvaluateCloseRequest(isDirty: true, isApplying: true));

            guard.CompleteApplyingNotice();
            Assert.False(guard.IsPromptActive);

            // Once applying finishes and state is clean, closing is allowed.
            Assert.Equal(
                CloseRequestDecision.AllowClose,
                guard.EvaluateCloseRequest(isDirty: false, isApplying: false));
        }

        [Fact]
        public void EvaluateCloseRequest_ExternalActiveDialog_IgnoresReentryWithoutStacking()
        {
            var guard = new UnsavedChangesGuard();

            Assert.Equal(
                CloseRequestDecision.IgnoreReentry,
                guard.EvaluateCloseRequest(isDirty: true, isApplying: false, hasActiveDialog: true));
            Assert.False(guard.IsPromptActive);

            Assert.Equal(
                CloseRequestDecision.IgnoreReentry,
                guard.EvaluateCloseRequest(isDirty: false, isApplying: true, hasActiveDialog: true));
            Assert.False(guard.IsPromptActive);

            // Clean and idle still allows close even if no unsaved changes exist.
            Assert.Equal(
                CloseRequestDecision.AllowClose,
                guard.EvaluateCloseRequest(isDirty: false, isApplying: false, hasActiveDialog: true));
        }

        [Fact]
        public void ResolvePromptCancel_RestoresInterceptionOnNextClose()
        {
            var guard = new UnsavedChangesGuard();

            Assert.Equal(
                CloseRequestDecision.PromptUser,
                guard.EvaluateCloseRequest(isDirty: true, isApplying: false));

            guard.ResolvePromptCancel();
            Assert.False(guard.IsPromptActive);
            Assert.False(guard.IsProgrammaticCloseApproved);

            Assert.Equal(
                CloseRequestDecision.PromptUser,
                guard.EvaluateCloseRequest(isDirty: true, isApplying: false));
        }

        [Fact]
        public void ResolvePromptDiscard_ApprovesProgrammaticClose()
        {
            var guard = new UnsavedChangesGuard();

            Assert.Equal(
                CloseRequestDecision.PromptUser,
                guard.EvaluateCloseRequest(isDirty: true, isApplying: false));

            guard.ResolvePromptDiscard();
            Assert.False(guard.IsPromptActive);
            Assert.True(guard.IsProgrammaticCloseApproved);

            // Re-entered AppWindow.Closing from programmatic Close() must pass through.
            Assert.Equal(
                CloseRequestDecision.AllowClose,
                guard.EvaluateCloseRequest(isDirty: true, isApplying: false));
        }

        [Fact]
        public void ApplyAndClose_Success_DeduplicatesWhileApplyingThenAllowsClose()
        {
            var guard = new UnsavedChangesGuard();

            Assert.Equal(
                CloseRequestDecision.PromptUser,
                guard.EvaluateCloseRequest(isDirty: true, isApplying: false));

            guard.BeginApplyAndClose();
            Assert.True(guard.IsPromptActive);
            Assert.False(guard.IsProgrammaticCloseApproved);

            // Duplicate close clicks while Apply / UAC is running must be deduplicated.
            Assert.Equal(
                CloseRequestDecision.IgnoreReentry,
                guard.EvaluateCloseRequest(isDirty: true, isApplying: true));

            bool shouldClose = guard.CompleteApplyAndClose(applySucceeded: true);
            Assert.True(shouldClose);
            Assert.False(guard.IsPromptActive);
            Assert.True(guard.IsProgrammaticCloseApproved);

            Assert.Equal(
                CloseRequestDecision.AllowClose,
                guard.EvaluateCloseRequest(isDirty: false, isApplying: false));
        }

        [Fact]
        public void ApplyAndClose_FailureOrUacCancel_StaysOpenAndRestoresInterception()
        {
            var guard = new UnsavedChangesGuard();

            Assert.Equal(
                CloseRequestDecision.PromptUser,
                guard.EvaluateCloseRequest(isDirty: true, isApplying: false));

            guard.BeginApplyAndClose();
            bool shouldClose = guard.CompleteApplyAndClose(applySucceeded: false);

            Assert.False(shouldClose);
            Assert.False(guard.IsPromptActive);
            Assert.False(guard.IsProgrammaticCloseApproved);

            // Subsequent close attempt must prompt again since changes are still unsaved.
            Assert.Equal(
                CloseRequestDecision.PromptUser,
                guard.EvaluateCloseRequest(isDirty: true, isApplying: false));
        }
    }
}
