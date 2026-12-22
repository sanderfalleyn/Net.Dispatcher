using FluentValidation;
using FluentValidation.Results;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;

namespace Net.Dispatcher.Forms;

/// <summary>
/// Shows the Validator's errors on the fields of an <see cref="EditForm"/> whose model is a Request.
/// When a field changes it runs only the Validator through <see cref="IDispatcher.ValidateAsync"/>;
/// on submit, wrap the send in <see cref="SubmitAsync{TResponse}"/> so a <see cref="ValidationException"/>
/// from the pipeline ends up on the fields too.
/// </summary>
public sealed class DispatcherValidation(IDispatcher dispatcher) : ComponentBase, IDisposable
{
    private EditContext? editContext;
    private ValidationMessageStore? messages;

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
        catch (ValidationException exception)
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
        catch (ValidationException exception)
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
        if (editContext is null || messages is null) return;

        try
        {
            var result = await dispatcher.ValidateAsync(editContext.Model);
            messages.Clear(field);
            foreach (var error in result.Errors.Where(error => error.PropertyName == field.FieldName))
            {
                messages.Add(field, error.ErrorMessage);
            }

            editContext.NotifyValidationStateChanged();
        }
        catch (Exception exception)
        {
            // Let the error boundary show it, as for any other exception in a page.
            await DispatchExceptionAsync(exception);
        }
    }

    private void ShowMessages(IEnumerable<ValidationFailure> errors)
    {
        if (editContext is null || messages is null) return;

        foreach (var error in errors)
        {
            messages.Add(editContext.Field(error.PropertyName), error.ErrorMessage);
        }

        editContext.NotifyValidationStateChanged();
    }

    private void ClearMessages()
    {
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
    }
}
