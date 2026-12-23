using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;

namespace Net.Dispatcher.Forms;

/// <summary>
/// Shows the Validator's errors on the fields of an <see cref="EditForm"/> whose model is a Request.
/// When a field changes it runs only the Validator through <see cref="IDispatcher.ValidateAsync"/>;
/// on submit, wrap the send in <see cref="SubmitAsync{TResponse}"/> so an <see cref="InvalidRequestException"/>
/// from the pipeline ends up on the fields too.
/// </summary>
public sealed class DispatcherValidation(IDispatcher dispatcher) : ComponentBase, IDisposable
{
    private readonly HashSet<FieldIdentifier> changed = [];
    private EditContext? editContext;
    private ValidationMessageStore? messages;

    // The number of the latest validation or submit: a slower one before it has nothing to say anymore.
    private int latest;

    [CascadingParameter]
    private EditContext? CurrentEditContext { get; set; }

    /// <summary>Sends the Request; returns null and shows the errors on the fields when it is invalid.</summary>
    public async Task<TResponse?> SubmitAsync<TResponse>(Func<Task<TResponse>> send)
        where TResponse : class
    {
        ClearMessages();
        try
        {
            return await send();
        }
        catch (InvalidRequestException exception)
        {
            ShowMessages(exception.Errors);
            return null;
        }
    }

    /// <summary>Sends the Command; returns false and shows the errors on the fields when it is invalid.</summary>
    public async Task<bool> SubmitAsync(Func<Task> send)
    {
        ClearMessages();
        try
        {
            await send();
            return true;
        }
        catch (InvalidRequestException exception)
        {
            ShowMessages(exception.Errors);
            return false;
        }
    }

    /// <inheritdoc />
    public void Dispose() => Detach();

    /// <inheritdoc />
    protected override void OnParametersSet()
    {
        if (CurrentEditContext is null) throw new InvalidOperationException($"{nameof(DispatcherValidation)} must be placed inside an EditForm.");
        if (ReferenceEquals(CurrentEditContext, editContext)) return;

        // The form got a new model, e.g. after a successful submit.
        Detach();
        editContext = CurrentEditContext;
        messages = new ValidationMessageStore(editContext);
        editContext.OnFieldChanged += OnFieldChanged;
    }

    private void OnFieldChanged(object? sender, FieldChangedEventArgs args) => _ = ValidateFieldAsync(args.FieldIdentifier);

    private async Task ValidateFieldAsync(FieldIdentifier field)
    {
        if (editContext is not { } form || messages is not { } store) return;

        changed.Add(field);
        var current = ++latest;
        try
        {
            var errors = await dispatcher.ValidateAsync(form.Model);
            if (current != latest) return;

            // Also the fields of the validations that this one overtook.
            foreach (var one in changed)
            {
                store.Clear(one);
            }

            foreach (var error in errors)
            {
                var about = FormFields.Find(form.Model, error.PropertyName);
                if (changed.Contains(about))
                {
                    store.Add(about, error.Message);
                }
            }

            changed.Clear();
            form.NotifyValidationStateChanged();
        }
        catch (Exception exception)
        {
            // Let the error boundary show it, as for any other exception in a page.
            await DispatchExceptionAsync(exception);
        }
    }

    private void ShowMessages(IEnumerable<ValidationError> errors)
    {
        if (editContext is null || messages is null) return;

        foreach (var error in errors)
        {
            messages.Add(FormFields.Find(editContext.Model, error.PropertyName), error.Message);
        }

        editContext.NotifyValidationStateChanged();
    }

    private void ClearMessages()
    {
        Overtake();
        messages?.Clear();
        editContext?.NotifyValidationStateChanged();
    }

    private void Detach()
    {
        if (editContext is null) return;

        editContext.OnFieldChanged -= OnFieldChanged;
        messages?.Clear();
        editContext = null;
        messages = null;
        Overtake();
    }

    private void Overtake()
    {
        latest++;
        changed.Clear();
    }
}
