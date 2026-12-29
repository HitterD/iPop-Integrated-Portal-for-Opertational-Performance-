namespace IPop.Web.Components.Files;

/// <summary>The editor page after a save that did not reach the NAS: the document is still open (None), or closed to get the copy.</summary>
public enum KeptStep { None, Preparing, Slow, Copy }
