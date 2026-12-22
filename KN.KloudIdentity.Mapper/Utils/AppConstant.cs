namespace KN.KloudIdentity.Mapper.Utils;

public class AppConstant
{
    public const string LoggerName = "KN.KloudIdentity.SCIM";
    public const string User = "system";
    public const string NtlmSoapClientName = "soap-ntlm";

    #region ASNB Bo Integration

    public const string AsnbBoRolesFieldName = "roles";
    public const string AsnbBoReportsFieldName = "reports";
    public const string AsnbBoIsCheckerFieldName = "isChecker";
    public const string AsnbBoIsExpireFieldName = "isExpire";
    public const string AsnbBoRolePrefix = "ROLE_";
    public const string AsnbBoRefundBoRoleValue = "ROLE_REFUND_BO";
    public const string AsnbBoHqOrBranchFieldName = "hqorbranch";
    public const string AsnbBoBranchIdFieldName = "branchid";
    public const string AsnbBoHqValue = "HQ";
    public const string AsnbBoHqBranchId = "ASNBJO001";
    public const string AsnbBoReferenceFormDataPath = "/api/v1/reference/formData";
    public const string AsnbBoAsnbMarker = "ASNB";
    public const string AsnbBoLeaveDateFormat = "dd/MM/yyyy";
    public const string AsnbBoDeleteIdFieldName = "id";
    public const string AsnbBoLockActionFieldName = "action";
    public const string AsnbBoLockActionValue = "LOCK";

    #endregion

    #region ASNB Kiosk Integration

    // Auth: POST {base}/api/TokenAuth/Authenticate
    public const string AsnbKioskTokenAuthPath = "/TokenAuth/Authenticate";
    public const string AsnbKioskApiPathSegment = "api";

    // GetAllUsers reply: result.kmsUserList
    public const string AsnbKioskUserListFieldName = "kmsUserList";

    // User payload / record fields
    public const string AsnbKioskLoginFieldName = "login";
    public const string AsnbKioskStatusFieldName = "status";
    public const string AsnbKioskGroupIdFieldName = "groupID";

    #endregion

    #region FATCA Integration

    // User payload / record fields
    public const string FatcaUsernameFieldName = "username";
    public const string FatcaRolesFieldName = "roles";
    public const string FatcaActionFieldName = "action";
    public const string FatcaAgentCodeFieldName = "agentCode";
    public const string FatcaBranchIdFieldName = "branchId";
    public const string FatcaIsActiveFieldName = "isActive";

    // Reply envelope: { status, data, timestamp, message }
    public const string FatcaDataFieldName = "data";
    public const string FatcaStatusFieldName = "status";
    public const string FatcaKeycloakStatusFieldName = "keycloakStatus";
    public const string FatcaMessageFieldName = "message";

    // Values of "action" (initiateUserUpdateRequest body) and of the last path segment
    // (initiateUserAccessRequest/{username}/{action})
    public const string FatcaActionUpdateUser = "UPDATE_USER";
    public const string FatcaActionUpdateUserRole = "UPDATE_USER_ROLE";
    public const string FatcaActionDisableUser = "DISABLE_USER";
    public const string FatcaActionEnableUser = "ENABLE_USER";
    public const string FatcaActionDeleteUser = "DELETE_USER";

    #endregion
}
