namespace Domain.Exceptions;

// The username a staff member typed does not match the subject's username —
// or the subject does not exist. Both cases are deliberately the same
// exception so a caller can never tell them apart (no user enumeration).
public class PiiRevealMismatchException() : Exception("The username does not match the user");
