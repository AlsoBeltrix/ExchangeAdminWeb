# CSV Bulk Upload Format

## Mailbox Permissions CSV

### Columns
- `Target` - Target mailbox (accepts SMTP, UPN, or SamAccountName)
- `User` - User to grant/revoke permissions (accepts SMTP, UPN, or SamAccountName, or, on a mailbox that lives on-premises, a well-known principal by its SID or full name, such as `NT AUTHORITY\SELF` or `S-1-1-0` for Everyone - a bare word such as `self` or `Everyone` is bound as an account; for a removal, also the entry's SID)
- `FullAccess` - Grant/revoke Full Access permission (True/False)
- `SendAs` - Grant/revoke Send As permission (True/False)
- `AutoMapping` - (Optional) Auto-add to Outlook for Full Access (True/False, defaults to True)

### Example - Add Permissions
```csv
Target,User,FullAccess,SendAs,AutoMapping
helpdesk@example.com,jsmith,True,True,True
finance@example.com,jdoe,True,False,False
sales@example.com,DOMAIN\bwilson,False,True,
```

### Example - Remove Permissions
```csv
Target,User,FullAccess,SendAs
helpdesk@example.com,jsmith,True,True
finance@example.com,jdoe,True,False
```

---

## Calendar Permissions CSV

### Columns (Set Mode)
- `Target` - Target mailbox (accepts SMTP, UPN, or SamAccountName). Calendar folder auto-detected.
- `User` - User to grant access (accepts SMTP, UPN, or SamAccountName, or `Default` / `Anonymous` for the calendar's built-in entries, on a mailbox on either side; Prevent Self-Grant does not apply to them and no grantee notice is sent; or, on a mailbox that lives on-premises, a well-known principal by its SID or full name, such as `S-1-1-0` for Everyone or `NT AUTHORITY\Authenticated Users` - a bare word is bound as an account)
- `AccessRight` - Permission level (see values below)

### Columns (Remove Mode)
- `Target` - Target mailbox (accepts SMTP, UPN, or SamAccountName). Calendar folder auto-detected.
- `User` - User to revoke access (accepts SMTP, UPN, or SamAccountName, or the entry's SID - alone or as the calendar shows it, `NT User:S-1-5-21-...` - or `Default` / `Anonymous`, or a well-known principal on a mailbox that lives on-premises; whether Exchange removes a built-in entry is not documented - set it to `None` to take its access away)

### AccessRight Values
- `Owner` - Full control
- `PublishingEditor` - Create, read, edit all items
- `Editor` - Create and edit all items
- `PublishingAuthor` - Create, read, edit own items
- `Author` - Create and edit own items
- `NonEditingAuthor` - Create and read all items
- `Contributor` - Create items only
- `Reviewer` - Read all items
- `LimitedDetails` - See free/busy, subject, and location
- `AvailabilityOnly` - See only free/busy time
- `None` - Remove all access

### Example - Set Permissions
```csv
Target,User,AccessRight
exec@example.com,assistant@example.com,Editor
manager@example.com,team@example.com,Reviewer
sales@example.com,finance@example.com,LimitedDetails
```

### Example - Remove Permissions
```csv
Target,User
exec@example.com,oldassistant@example.com
manager@example.com,exemployee@example.com
```

---

## Notes

- **Identity Formats**: All `Target` and `User` fields accept:
  - SMTP address: `user@example.com`
  - UPN: `user@example.onmicrosoft.com`
  - SamAccountName: `DOMAIN\user` or just `user`

- **Calendar Folders**: The app automatically detects the correct calendar folder name for each mailbox (handles international/localized folder names like "Kalender", "Calendrier", etc.)

- **Boolean Values**: Use `True` or `False` (case-insensitive). Any other value is rejected with an error. Optional boolean fields left blank use their documented default.

- **File Size Limit**: 10 MB maximum CSV file size

- **Error Handling**: If any row fails, the operation continues. Results show success count, failed count, and error details for each failed row.
