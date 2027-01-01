namespace AmtPtpControlPanel.WinUI3
{
    public enum CloseRequestDecision
    {
        AllowClose,
        PromptUser,
        BlockWhileApplying,
        IgnoreReentry
    }

    /// <summary>
    /// Pure state machine coordinating window close interception when trackpad driver
    /// settings have unsaved changes or an Apply operation is currently in progress.
    /// </summary>
    public sealed class UnsavedChangesGuard
    {
        private bool _allowNextClose;
        private bool _isPromptActive;

        public bool IsPromptActive => _isPromptActive;
        public bool IsProgrammaticCloseApproved => _allowNextClose;

        public CloseRequestDecision EvaluateCloseRequest(
            bool isDirty,
            bool isApplying,
            bool hasActiveDialog = false)
        {
            if (_allowNextClose)
                return CloseRequestDecision.AllowClose;

            if (_isPromptActive)
                return CloseRequestDecision.IgnoreReentry;

            if (isApplying)
            {
                if (hasActiveDialog)
                    return CloseRequestDecision.IgnoreReentry;

                _isPromptActive = true;
                return CloseRequestDecision.BlockWhileApplying;
            }

            if (!isDirty)
                return CloseRequestDecision.AllowClose;

            if (hasActiveDialog)
                return CloseRequestDecision.IgnoreReentry;

            _isPromptActive = true;
            return CloseRequestDecision.PromptUser;
        }

        public void CompleteApplyingNotice()
        {
            _isPromptActive = false;
        }

        public void ResolvePromptCancel()
        {
            _isPromptActive = false;
            _allowNextClose = false;
        }

        public void ResolvePromptDiscard()
        {
            _isPromptActive = false;
            _allowNextClose = true;
        }

        public void BeginApplyAndClose()
        {
            // Keep prompt/close flow active so duplicate close requests during
            // Apply / UAC elevation are deduplicated instead of stacking dialogs.
            _isPromptActive = true;
            _allowNextClose = false;
        }

        public bool CompleteApplyAndClose(bool applySucceeded)
        {
            _isPromptActive = false;
            _allowNextClose = applySucceeded;
            return applySucceeded;
        }
    }
}
