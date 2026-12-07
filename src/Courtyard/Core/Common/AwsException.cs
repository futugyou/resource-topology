namespace Courtyard.Core.Common;

using System.Collections.Immutable;

public class AwsException : Exception
{

    private static readonly Dictionary<string, string> JSON_TYPE_BY_QUERY_CODE = new()
    {
        ["AWS.SimpleQueueService.NonExistentQueue"] = "QueueDoesNotExist",
        ["QueueAlreadyExists"] = "QueueNameExists",
        ["ReceiptHandleIsInvalid"] = "ReceiptHandleIsInvalid",
        ["AWS.SimpleQueueService.TooManyEntriesInBatchRequest"] = "TooManyEntriesInBatchRequest",
        ["AWS.SimpleQueueService.EmptyBatchRequest"] = "EmptyBatchRequest",
        ["BatchEntryIdNotUnique"] = "BatchEntryIdNotDistinct",
    };

    private readonly string errorCode;
    private readonly int httpStatus;
    private readonly Dictionary<string, object>? extendedData;

    public AwsException(string errorCode, string message, int httpStatus) : this(errorCode, message, httpStatus, null)
    {

    }

    public AwsException(string errorCode, string message, int httpStatus, Dictionary<string, object>? extendedData) : base(message)
    {
        this.errorCode = errorCode;
        this.httpStatus = httpStatus;
        this.extendedData = extendedData != null ? new(extendedData) : null;
    }

    public string GetErrorCode()
    {
        return errorCode;
    }

    public int GetHttpStatus()
    {
        return httpStatus;
    }

    public ImmutableDictionary<string, object>? GetExtendedData()
    {
        return extendedData != null ? ImmutableDictionary.CreateRange(extendedData) : null;
    }
    public string JsonType()
    {
        return JSON_TYPE_BY_QUERY_CODE[errorCode] ?? errorCode;
    }
}