namespace Courtyard.Core.Common;

public static class AwsArnUtils
{
     public record Arn(string Partition, string Service, string Region, string AccountId, string Resource) { }

     public static Arn Parse(string arn)
     {
          if (string.IsNullOrEmpty(arn))
          {
               throw new Exception("ARN must not be null or blank");
          }
          string[] parts = arn.Split(":", 6); // partition-literal: the one ARN parser
          if (parts.Length < 6 || !"arn".Equals(parts[0]))
          {
               throw new Exception("Invalid ARN: " + arn);
          }
          return new Arn(parts[1], parts[2], parts[3], parts[4], parts[5]);
     }

     public static bool IsArnFor(string value, string service)
     {
          return IsArn(value) && value.Split(":", 6)[2].Equals(service);
     }

     public static bool IsArn(string value)
     {
          if (string.IsNullOrEmpty(value))
          {
               return false;
          }
          string[] parts = value.Split(":", 6);
          return parts.Length == 6 && "arn".Equals(parts[0]);
     }
}