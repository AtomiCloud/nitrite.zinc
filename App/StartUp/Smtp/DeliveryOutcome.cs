namespace App.StartUp.Smtp;

// The outcome of a send is explicit: a policy-suppressed email is NOT a delivered one
public enum DeliveryOutcome
{
  Delivered,
  Suppressed,
}
