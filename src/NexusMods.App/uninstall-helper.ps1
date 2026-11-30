param (
    [Parameter(Mandatory=$true)][string]$FilesToDeletePath,
    [Parameter(Mandatory=$true)][string]$DirectoriesToDeletePath
)

# Afterburn: -LiteralPath everywhere, so [ ] * ? in a folder name are never treated as wildcards (which could match
# and delete other folders). Folders are deleted with .NET's Directory.Delete, which removes junctions and symbolic
# links themselves instead of following them into the folders they point to.
function DeleteFile {
    param ([string]$FilePath)

    if ([string]::IsNullOrWhiteSpace($FilePath)) { return }
    if (Test-Path -LiteralPath $FilePath -PathType Leaf) {
        Remove-Item -LiteralPath $FilePath -Force -ErrorAction SilentlyContinue
    }
}

function DeleteDirectory {
    param ([string]$DirectoryPath)

    if ([string]::IsNullOrWhiteSpace($DirectoryPath)) { return }
    if (Test-Path -LiteralPath $DirectoryPath -PathType Container) {
        try {
            $item = Get-Item -LiteralPath $DirectoryPath -Force
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
                # The folder itself is a link: remove only the link.
                [IO.Directory]::Delete($item.FullName, $false)
            } else {
                [IO.Directory]::Delete($item.FullName, $true)
            }
        } catch {
            # best effort, like before
        }
    }
}

# Kill the App Client and Server
Stop-Process -Name "Afterburn","NexusMods.App" -Force -ErrorAction SilentlyContinue

# Note(Sewer) Ensure the process handles are freed, just in case.
Start-Sleep -Seconds 1

# Read the list of files to delete from the text file
$FilesToDelete = Get-Content -LiteralPath $FilesToDeletePath

# Delete each file
foreach ($File in $FilesToDelete) {
    DeleteFile -FilePath $File
}

# Read the list of directories to delete from the text file
$DirectoriesToDelete = Get-Content -LiteralPath $DirectoriesToDeletePath

# Delete each directory
foreach ($Directory in $DirectoriesToDelete) {
    DeleteDirectory -DirectoryPath $Directory
}
