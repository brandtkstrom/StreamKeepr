Confirmation dialogs for destructive actions: delete a recording (from the title block's More menu or from a row in the library), stop a recording, remove a channel.

## Build it from

Use `IDialogService.ShowMessageBoxAsync` for plain confirms, or a `MudDialog` component when the body needs an error banner or a busy state:

```razor
<MudDialog>
    <TitleContent><MudText Typo="Typo.h6">Delete recording?</MudText></TitleContent>
    <DialogContent>
        @* The recording (thumbnail, title, channel, date), then one line per effect. *@
        <ul class="sk-delete-effects">
            <li><MudIcon Icon="@Icons.Material.Rounded.DeleteForever" /><span>The video, chat and watch progress are removed permanently.</span></li>
            <li><MudIcon Icon="@Icons.Material.Rounded.Storage" /><span>Frees <b>12.4 GB</b> of disk space.</span></li>
        </ul>
        @if (_error is not null)
        {
            <MudAlert Severity="Severity.Error" Variant="Variant.Text" Dense="true" role="alert">@_error</MudAlert>
        }
    </DialogContent>
    <DialogActions>
        <MudButton OnClick="Cancel">Cancel</MudButton>
        <MudButton Variant="Variant.Filled" Color="Color.Error" Disabled="_deleting" OnClick="Confirm">Delete</MudButton>
    </DialogActions>
</MudDialog>
```

`DialogOptions`: `MaxWidth = MaxWidth.ExtraSmall`, `FullWidth = true`. Escape and the backdrop close the dialog while idle and are ignored while busy. MudBlazor renders an open dialog with the options it was shown with, so the repo's `ConfirmDialog` handles both itself rather than switching `CloseOnEscapeKey`/`BackdropClick` mid-call. Focus lands on Cancel (`DefaultFocus.FirstChild` on the `MudDialog`).

## Rules

- The title names the thing as a question ("Stop recording for nightjar_tv?"). The body states the consequence in one or two sentences, in `body1`.
- Cancel (text, `Color.Default`) comes first, and the confirm (filled, `Color.Error`) is last and repeats the verb.
- Deleting a recording shows which one (thumbnail, title, channel, date) and lists what is removed and the disk space freed. Red is for the confirm and for errors, not for the consequence.
- While working, disable both buttons and set `aria-busy`; when the work can take more than a moment, the confirm shows a spinner and the verb in progress ("Deleting…"). On failure, keep the dialog open and show the error in an alert (`role="alert"`).
- Ground `surface`, `radius-lg`, `elevation-24`, over `overlay-dark`.
